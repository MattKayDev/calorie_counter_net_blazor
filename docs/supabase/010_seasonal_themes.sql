-- Add Seasonal Theme columns to user_profiles
-- Run this once in the Supabase SQL Editor.

alter table public.user_profiles
    add column if not exists seasonal_theme_mode integer not null default 0,
    add column if not exists manual_seasonal_theme integer not null default 9;
