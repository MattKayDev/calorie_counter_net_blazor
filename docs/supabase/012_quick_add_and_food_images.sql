-- Add Diary Quick Add Style, Food Photos toggle, and FoodItem image_url column
-- Run this once in the Supabase SQL Editor.

alter table public.user_profiles
    add column if not exists diary_quick_add_style integer not null default 0,
    add column if not exists show_food_images boolean not null default false;

alter table public.food_items
    add column if not exists image_url text null;
