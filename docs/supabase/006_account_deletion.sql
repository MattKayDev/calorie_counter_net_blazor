-- Account self-deletion RPC (required for GDPR & App Store compliance)
-- Deletes the signed-in user's private cloud data and auth.users account.
-- Run this once in the Supabase SQL Editor.

create or replace function public.delete_own_account()
returns void
language plpgsql
security definer
set search_path = public, auth
as $$
declare
    v_uid uuid := auth.uid();
begin
    if v_uid is null then
        raise exception 'Sign in required to delete your account.';
    end if;

    -- Remove private custom foods owned by this user
    delete from public.food_items
    where owner_user_id = v_uid;

    -- Scrub email from any submitted problem reports before deleting the auth record
    update public.problem_reports
    set user_email = null
    where user_id = v_uid;

    -- Delete auth user (cascades to user_entitlements, user_profiles, meal_slots,
    -- meals, food_log_entries, body_measurements, water_logs, diary_shares, shared_items)
    delete from auth.users
    where id = v_uid;
end;
$$;

revoke all on function public.delete_own_account() from public;
grant execute on function public.delete_own_account() to authenticated;
