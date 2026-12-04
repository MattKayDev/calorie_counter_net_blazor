-- Web Push daily logging reminders (iOS 16.4+ Home Screen PWA & modern browsers)
-- Run this once in the Supabase SQL Editor.

create table if not exists public.push_subscriptions (
    id uuid primary key default gen_random_uuid(),
    user_id uuid not null references auth.users(id) on delete cascade,
    endpoint text not null unique,
    p256dh text not null,
    auth text not null,
    reminder_time text not null default '19:00',
    timezone text not null default 'UTC',
    enabled boolean not null default true,
    updated_at_utc timestamptz not null default timezone('utc', now())
);

create index if not exists ix_push_subscriptions_user on public.push_subscriptions (user_id);
create index if not exists ix_push_subscriptions_enabled on public.push_subscriptions (enabled, reminder_time);

alter table public.push_subscriptions enable row level security;

drop policy if exists "Users manage own push subscriptions" on public.push_subscriptions;
create policy "Users manage own push subscriptions"
    on public.push_subscriptions for all to authenticated
    using (auth.uid() = user_id)
    with check (auth.uid() = user_id);
