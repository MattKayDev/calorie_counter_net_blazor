-- Web Push daily reminder tracking + 15-minute pg_cron schedule
-- 1. First deploy the Edge Function: supabase/functions/send-daily-reminders/index.ts
-- 2. Set Edge Function secrets (from ignored/web_push_secrets.txt):
--      VAPID_PUBLIC_KEY, VAPID_PRIVATE_KEY, VAPID_SUBJECT, CRON_SECRET
-- 3. Replace <PASTE_CRON_SECRET_HERE> below with your CRON_SECRET and run this in Supabase SQL Editor.

alter table public.push_subscriptions
    add column if not exists last_sent_date date null;

create extension if not exists pg_cron with schema extensions;
create extension if not exists pg_net with schema extensions;

-- Remove existing schedule if re-running
select cron.unschedule('ct-send-daily-reminders')
where exists (select 1 from cron.job where jobname = 'ct-send-daily-reminders');

-- Trigger the Edge Function every 15 minutes
select cron.schedule(
    'ct-send-daily-reminders',
    '*/15 * * * *',
    $$
    select net.http_post(
        url := 'https://udzbeznozftllvubqpux.supabase.co/functions/v1/send-daily-reminders',
        headers := jsonb_build_object(
            'Content-Type', 'application/json',
            'x-cron-secret', '<PASTE_CRON_SECRET_HERE>'
        ),
        body := '{}'::jsonb
    );
    $$
);
