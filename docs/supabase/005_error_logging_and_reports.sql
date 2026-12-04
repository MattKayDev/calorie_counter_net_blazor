-- Phase 4 patch + Error Logging & Problem Reports
-- Run this in Supabase Dashboard -> SQL Editor

-- 1. Fix ambiguous "status" column reference in accept_diary_share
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

-- 2. Automatic technical error log table (viewable in Supabase Dashboard)
create table if not exists public.app_errors (
    id uuid primary key default gen_random_uuid(),
    user_id uuid null references auth.users(id) on delete set null,
    app_version text not null,
    area text not null,
    message text not null,
    details text null,
    created_at_utc timestamptz not null default timezone('utc', now())
);

create index if not exists ix_app_errors_created on public.app_errors (created_at_utc desc);

alter table public.app_errors enable row level security;

drop policy if exists "Clients can log app errors" on public.app_errors;
create policy "Clients can log app errors"
    on public.app_errors for insert to anon, authenticated
    with check (user_id is null or user_id = auth.uid());

-- 3. User-submitted problem reports (with latest error + app version attached)
create table if not exists public.problem_reports (
    id uuid primary key default gen_random_uuid(),
    user_id uuid null references auth.users(id) on delete set null,
    contact_email text null,
    app_version text not null,
    description text not null,
    latest_error text null,
    latest_error_area text null,
    latest_error_at_utc timestamptz null,
    status text not null default 'open' check (status in ('open', 'reviewed', 'resolved')),
    created_at_utc timestamptz not null default timezone('utc', now())
);

create index if not exists ix_problem_reports_created on public.problem_reports (created_at_utc desc);

alter table public.problem_reports enable row level security;

drop policy if exists "Clients can submit problem reports" on public.problem_reports;
create policy "Clients can submit problem reports"
    on public.problem_reports for insert to anon, authenticated
    with check (user_id is null or user_id = auth.uid());
