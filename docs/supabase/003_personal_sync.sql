-- Phase 3: Local-first personal data sync tables + server-enforced 14-day Free vs Pro window
-- Run this in Supabase Dashboard -> SQL Editor

create or replace function public.is_pro_user(uid uuid)
returns boolean
language sql
stable
security definer
set search_path = public
as $$
    select exists (
        select 1
        from public.user_entitlements
        where user_id = uid
          and tier = 'pro'
          and (valid_until is null or valid_until > timezone('utc', now()))
    );
$$;

-- 1. User Profiles (1 row per user)
create table if not exists public.user_profiles (
    user_id uuid primary key references auth.users(id) on delete cascade,
    daily_calorie_goal double precision not null default 2000,
    protein_goal_g double precision not null default 120,
    carbs_goal_g double precision not null default 225,
    fat_goal_g double precision not null default 65,
    saturated_fat_goal_g double precision not null default 20,
    sugar_goal_g double precision not null default 45,
    salt_goal_g double precision not null default 6,
    fibre_goal_g double precision not null default 30,
    height_cm double precision null,
    age_years integer null default 30,
    biological_sex integer not null default 0,
    activity_level integer not null default 2,
    goal_weight_kg double precision null,
    weekly_weight_change_kg double precision not null default -0.5,
    daily_water_goal_ml integer not null default 2000,
    theme_mode integer not null default 0,
    color_scheme integer not null default 0,
    unit_system integer not null default 0,
    pin_calorie_summary boolean not null default true,
    summary_style integer not null default 0,
    show_foods_in_bottom_nav boolean not null default true,
    updated_at_utc timestamptz not null default timezone('utc', now())
);

-- 2. Meal Slots (composite PK so all users can share deterministic default slot IDs)
create table if not exists public.meal_slots (
    user_id uuid not null references auth.users(id) on delete cascade,
    id uuid not null,
    name text not null,
    icon text not null default 'foods',
    sort_order integer not null default 0,
    is_archived boolean not null default false,
    updated_at_utc timestamptz not null default timezone('utc', now()),
    primary key (user_id, id)
);

-- 3. Saved Meals (with atomic ingredients_json snapshot)
create table if not exists public.meals (
    user_id uuid not null references auth.users(id) on delete cascade,
    id uuid not null,
    name text not null,
    notes text null,
    default_servings double precision not null default 1,
    ingredients_json jsonb not null default '[]'::jsonb,
    is_deleted boolean not null default false,
    updated_at_utc timestamptz not null default timezone('utc', now()),
    primary key (user_id, id)
);

-- 4. Food Log Entries (14-day window on Free, unlimited on Pro)
create table if not exists public.food_log_entries (
    user_id uuid not null references auth.users(id) on delete cascade,
    id uuid not null,
    date date not null,
    meal_slot_id uuid not null,
    food_item_id uuid null,
    meal_id uuid null,
    name_snapshot text not null,
    brand_snapshot text null,
    quantity_grams double precision not null default 0,
    servings double precision not null default 1,
    serving_label text not null default '100g',
    measurement_unit text not null default 'g',
    calories_kcal double precision not null default 0,
    fat_g double precision not null default 0,
    saturated_fat_g double precision not null default 0,
    carbs_g double precision not null default 0,
    sugars_g double precision not null default 0,
    fibre_g double precision not null default 0,
    protein_g double precision not null default 0,
    salt_g double precision not null default 0,
    is_deleted boolean not null default false,
    logged_at_utc timestamptz not null default timezone('utc', now()),
    updated_at_utc timestamptz not null default timezone('utc', now()),
    primary key (user_id, id)
);

create index if not exists ix_food_log_entries_user_date on public.food_log_entries (user_id, date);

-- 5. Body Measurements (14-day window on Free, unlimited on Pro)
create table if not exists public.body_measurements (
    user_id uuid not null references auth.users(id) on delete cascade,
    id uuid not null,
    date date not null,
    weight_kg double precision null,
    height_cm double precision null,
    neck_cm double precision null,
    waist_cm double precision null,
    hip_cm double precision null,
    manual_body_fat_percent double precision null,
    computed_bmi double precision null,
    computed_body_fat_percent double precision null,
    notes text null,
    is_deleted boolean not null default false,
    updated_at_utc timestamptz not null default timezone('utc', now()),
    primary key (user_id, id)
);

create index if not exists ix_body_measurements_user_date on public.body_measurements (user_id, date);

-- 6. Water Logs (14-day window on Free, unlimited on Pro)
create table if not exists public.water_logs (
    user_id uuid not null references auth.users(id) on delete cascade,
    date date not null,
    amount_ml integer not null default 0,
    updated_at_utc timestamptz not null default timezone('utc', now()),
    primary key (user_id, date)
);

-- Enable Row Level Security on all tables
alter table public.user_profiles enable row level security;
alter table public.meal_slots enable row level security;
alter table public.meals enable row level security;
alter table public.food_log_entries enable row level security;
alter table public.body_measurements enable row level security;
alter table public.water_logs enable row level security;

-- Policies for always-synced setup tables
drop policy if exists "Users manage own profile" on public.user_profiles;
create policy "Users manage own profile"
    on public.user_profiles for all to authenticated
    using (auth.uid() = user_id)
    with check (auth.uid() = user_id);

drop policy if exists "Users manage own meal slots" on public.meal_slots;
create policy "Users manage own meal slots"
    on public.meal_slots for all to authenticated
    using (auth.uid() = user_id)
    with check (auth.uid() = user_id);

drop policy if exists "Users manage own meals" on public.meals;
create policy "Users manage own meals"
    on public.meals for all to authenticated
    using (auth.uid() = user_id)
    with check (auth.uid() = user_id);

-- Policies for history tables (14-day window on Free, unlimited on Pro)
drop policy if exists "Users manage own food logs within tier window" on public.food_log_entries;
create policy "Users manage own food logs within tier window"
    on public.food_log_entries for all to authenticated
    using (auth.uid() = user_id and (date >= (current_date - interval '14 days')::date or public.is_pro_user(auth.uid())))
    with check (auth.uid() = user_id and (date >= (current_date - interval '14 days')::date or public.is_pro_user(auth.uid())));

drop policy if exists "Users manage own body measurements within tier window" on public.body_measurements;
create policy "Users manage own body measurements within tier window"
    on public.body_measurements for all to authenticated
    using (auth.uid() = user_id and (date >= (current_date - interval '14 days')::date or public.is_pro_user(auth.uid())))
    with check (auth.uid() = user_id and (date >= (current_date - interval '14 days')::date or public.is_pro_user(auth.uid())));

drop policy if exists "Users manage own water logs within tier window" on public.water_logs;
create policy "Users manage own water logs within tier window"
    on public.water_logs for all to authenticated
    using (auth.uid() = user_id and (date >= (current_date - interval '14 days')::date or public.is_pro_user(auth.uid())))
    with check (auth.uid() = user_id and (date >= (current_date - interval '14 days')::date or public.is_pro_user(auth.uid())));
