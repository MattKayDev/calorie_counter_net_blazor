-- Manual Velocal Pro / Free Toggle Helper (run in Supabase SQL Editor)
-- After running, tap "Refresh Plan" inside Settings -> Account (or reopen the app).

-- 1. List accounts and their current plan tier:
select u.id, u.email, coalesce(e.tier, 'free') as tier, e.valid_until
from auth.users u
left join public.user_entitlements e on e.user_id = u.id
order by u.created_at desc;

-- 2. Grant Velocal Pro (permanent) to an account by email:
-- insert into public.user_entitlements (user_id, tier, valid_until)
-- select id, 'pro', null
-- from auth.users
-- where lower(email) = lower('you@example.com')
-- on conflict (user_id) do update
-- set tier = 'pro', valid_until = null, updated_at_utc = timezone('utc', now());

-- 3. Revert an account back to Free by email:
-- update public.user_entitlements
-- set tier = 'free', valid_until = null, updated_at_utc = timezone('utc', now())
-- where user_id = (select id from auth.users where lower(email) = lower('you@example.com'));
