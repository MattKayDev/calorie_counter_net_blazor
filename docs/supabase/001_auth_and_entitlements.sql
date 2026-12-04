-- Phase 1: User entitlements table & automatic free-tier trigger
-- Run this in Supabase Dashboard -> SQL Editor

create table if not exists public.user_entitlements (
    user_id uuid primary key references auth.users(id) on delete cascade,
    tier text not null default 'free' check (tier in ('free', 'pro')),
    valid_until timestamptz null,
    created_at_utc timestamptz not null default timezone('utc', now()),
    updated_at_utc timestamptz not null default timezone('utc', now())
);

alter table public.user_entitlements enable row level security;

-- Users can read their own tier, but cannot modify it from the client
drop policy if exists "Users can view own entitlement" on public.user_entitlements;
create policy "Users can view own entitlement"
    on public.user_entitlements
    for select
    to authenticated
    using (auth.uid() = user_id);

-- Automatically create a 'free' entitlement row whenever a new user signs up
create or replace function public.handle_new_user_entitlement()
returns trigger
language plpgsql
security definer
set search_path = public
as $$
begin
    insert into public.user_entitlements (user_id, tier)
    values (new.id, 'free')
    on conflict (user_id) do nothing;
    return new;
end;
$$;

drop trigger if exists on_auth_user_created_entitlement on auth.users;
create trigger on_auth_user_created_entitlement
    after insert on auth.users
    for each row
    execute function public.handle_new_user_entitlement();
