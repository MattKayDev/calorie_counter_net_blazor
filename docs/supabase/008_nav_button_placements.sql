-- Add Settings & Calendar button placement columns to user_profiles
-- Run this once in the Supabase SQL Editor.

alter table public.user_profiles
    add column if not exists settings_button_placement integer not null default 0,
    add column if not exists calendar_button_placement integer not null default 1;
