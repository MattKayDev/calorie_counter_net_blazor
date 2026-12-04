-- Phase 4: Food/Meal snapshot sharing + Read-only Shared Diaries
-- Run this in Supabase Dashboard -> SQL Editor

-- 1. Snapshot sharing for single custom foods and saved meals
create table if not exists public.shared_items (
    id uuid primary key default gen_random_uuid(),
    share_code text not null unique,
    owner_user_id uuid not null references auth.users(id) on delete cascade,
    item_type text not null check (item_type in ('food', 'meal')),
    title text not null,
    payload_json jsonb not null,
    created_at_utc timestamptz not null default timezone('utc', now())
);

create index if not exists ix_shared_items_owner on public.shared_items (owner_user_id);

alter table public.shared_items enable row level security;

drop policy if exists "Anyone can read shared item by code" on public.shared_items;
create policy "Anyone can read shared item by code"
    on public.shared_items for select to anon, authenticated
    using (true);

drop policy if exists "Authenticated users can create shared items" on public.shared_items;
create policy "Authenticated users can create shared items"
    on public.shared_items for insert to authenticated
    with check (auth.uid() = owner_user_id);

drop policy if exists "Owners can delete own shared items" on public.shared_items;
create policy "Owners can delete own shared items"
    on public.shared_items for delete to authenticated
    using (auth.uid() = owner_user_id);

-- 2. Read-only Diary Sharing
create table if not exists public.diary_shares (
    id uuid primary key default gen_random_uuid(),
    owner_user_id uuid not null references auth.users(id) on delete cascade,
    viewer_user_id uuid null references auth.users(id) on delete cascade,
    invite_code text not null unique,
    owner_label text not null,
    share_body_metrics boolean not null default false,
    status text not null default 'pending' check (status in ('pending', 'accepted', 'revoked')),
    created_at_utc timestamptz not null default timezone('utc', now()),
    updated_at_utc timestamptz not null default timezone('utc', now())
);

create index if not exists ix_diary_shares_owner on public.diary_shares (owner_user_id);
create index if not exists ix_diary_shares_viewer on public.diary_shares (viewer_user_id);

alter table public.diary_shares enable row level security;

drop policy if exists "Owners manage own diary shares" on public.diary_shares;
create policy "Owners manage own diary shares"
    on public.diary_shares for all to authenticated
    using (auth.uid() = owner_user_id)
    with check (auth.uid() = owner_user_id);

drop policy if exists "Viewers can see accepted diary shares" on public.diary_shares;
create policy "Viewers can see accepted diary shares"
    on public.diary_shares for select to authenticated
    using (auth.uid() = viewer_user_id and status = 'accepted');

-- Safe RPC for a signed-in user to claim a pending invite code
create or replace function public.accept_diary_share(p_invite_code text)
returns table (
    id uuid,
    owner_user_id uuid,
    owner_label text,
    share_body_metrics boolean,
    status text
)
language plpgsql
security definer
set search_path = public
as $$
declare
    v_uid uuid := auth.uid();
    v_code text := upper(trim(coalesce(p_invite_code, '')));
    v_row public.diary_shares%rowtype;
begin
    if v_uid is null then
        raise exception 'Sign in required to accept a diary share.';
    end if;

    select ds.* into v_row
    from public.diary_shares ds
    where upper(ds.invite_code) = v_code
      and ds.status = 'pending'
    limit 1;

    if not found then
        raise exception 'Invite code not found or already used.';
    end if;

    if v_row.owner_user_id = v_uid then
        raise exception 'You cannot accept your own diary invite.';
    end if;

    update public.diary_shares ds
    set viewer_user_id = v_uid,
        status = 'accepted',
        updated_at_utc = timezone('utc', now())
    where ds.id = v_row.id;

    return query
    select v_row.id, v_row.owner_user_id, v_row.owner_label, v_row.share_body_metrics, 'accepted'::text;
end;
$$;

-- RLS helper functions for strict read-only diary access
create or replace function public.can_view_shared_diary(target_user_id uuid)
returns boolean
language sql
stable
security definer
set search_path = public
as $$
    select exists (
        select 1
        from public.diary_shares
        where owner_user_id = target_user_id
          and viewer_user_id = auth.uid()
          and status = 'accepted'
    );
$$;

create or replace function public.can_view_shared_body_metrics(target_user_id uuid)
returns boolean
language sql
stable
security definer
set search_path = public
as $$
    select exists (
        select 1
        from public.diary_shares
        where owner_user_id = target_user_id
          and viewer_user_id = auth.uid()
          and status = 'accepted'
          and share_body_metrics = true
    );
$$;

-- Strict SELECT-only policies for accepted viewers
drop policy if exists "Accepted viewers can read shared profile" on public.user_profiles;
create policy "Accepted viewers can read shared profile"
    on public.user_profiles for select to authenticated
    using (public.can_view_shared_diary(user_id));

drop policy if exists "Accepted viewers can read shared meal slots" on public.meal_slots;
create policy "Accepted viewers can read shared meal slots"
    on public.meal_slots for select to authenticated
    using (public.can_view_shared_diary(user_id));

drop policy if exists "Accepted viewers can read shared food logs" on public.food_log_entries;
create policy "Accepted viewers can read shared food logs"
    on public.food_log_entries for select to authenticated
    using (public.can_view_shared_diary(user_id));

drop policy if exists "Accepted viewers can read shared water logs" on public.water_logs;
create policy "Accepted viewers can read shared water logs"
    on public.water_logs for select to authenticated
    using (public.can_view_shared_diary(user_id));

drop policy if exists "Accepted viewers can read shared body measurements" on public.body_measurements;
create policy "Accepted viewers can read shared body measurements"
    on public.body_measurements for select to authenticated
    using (public.can_view_shared_body_metrics(user_id));
