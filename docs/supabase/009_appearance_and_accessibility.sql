-- Add Page Title Alignment, Bottom Nav Icon Size, and Accessibility columns to user_profiles
-- Run this once in the Supabase SQL Editor.

alter table public.user_profiles
    add column if not exists page_title_alignment integer not null default 0,
    add column if not exists bottom_nav_icon_size integer not null default 1,
    add column if not exists text_scale integer not null default 0,
    add column if not exists high_contrast boolean not null default false,
    add column if not exists reduce_motion boolean not null default false;
