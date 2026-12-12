-- Phase 5 Release Hardening: Restrict SECURITY DEFINER function execution
-- Revokes unnecessary PUBLIC/anon RPC access while keeping authenticated & trigger usage working.

revoke execute on function public.handle_new_user_entitlement() from public, anon, authenticated;

revoke execute on function public.accept_diary_share(text) from public, anon;
grant execute on function public.accept_diary_share(text) to authenticated;

revoke execute on function public.delete_own_account() from public, anon;
grant execute on function public.delete_own_account() to authenticated;

revoke execute on function public.can_view_shared_diary(uuid) from public, anon;
grant execute on function public.can_view_shared_diary(uuid) to authenticated;

revoke execute on function public.can_view_shared_body_metrics(uuid) from public, anon;
grant execute on function public.can_view_shared_body_metrics(uuid) to authenticated;

revoke execute on function public.is_pro_user(uuid) from public, anon;
grant execute on function public.is_pro_user(uuid) to authenticated;
