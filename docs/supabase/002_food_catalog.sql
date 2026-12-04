-- Phase 2: Hybrid Cloud Food Catalog (shared community/API items + private custom foods)
-- Run this in Supabase Dashboard -> SQL Editor

create table if not exists public.food_items (
    id uuid primary key,
    owner_user_id uuid null references auth.users(id) on delete cascade,
    name text not null,
    brand text null,
    barcode text null,
    external_id text null,
    source integer not null default 0,
    serving_size_g double precision not null default 100,
    serving_description text not null default '100g',
    measurement_unit text not null default 'g',
    calories_per_100g double precision not null default 0,
    fat_per_100g double precision not null default 0,
    saturated_fat_per_100g double precision not null default 0,
    carbs_per_100g double precision not null default 0,
    sugars_per_100g double precision not null default 0,
    fibre_per_100g double precision not null default 0,
    protein_per_100g double precision not null default 0,
    salt_per_100g double precision not null default 0,
    is_deleted boolean not null default false,
    updated_at_utc timestamptz not null default timezone('utc', now())
);

-- Deduplication for shared API-cached items + fast lookup indexes
create unique index if not exists ux_food_items_shared_barcode
    on public.food_items (barcode)
    where owner_user_id is null and barcode is not null and is_deleted = false;

create unique index if not exists ux_food_items_shared_external_id
    on public.food_items (external_id)
    where owner_user_id is null and external_id is not null and is_deleted = false;

create index if not exists ix_food_items_owner on public.food_items (owner_user_id);
create index if not exists ix_food_items_barcode on public.food_items (barcode);
create index if not exists ix_food_items_name_lower on public.food_items (lower(name));

alter table public.food_items enable row level security;

-- 1. Everyone (including guests) can read the shared catalog
drop policy if exists "Public can read shared food catalog" on public.food_items;
create policy "Public can read shared food catalog"
    on public.food_items
    for select
    to anon, authenticated
    using (owner_user_id is null and is_deleted = false);

-- 2. Signed-in users can read their own private custom foods
drop policy if exists "Users can read own custom foods" on public.food_items;
create policy "Users can read own custom foods"
    on public.food_items
    for select
    to authenticated
    using (owner_user_id = auth.uid());

-- 3. Signed-in users can cache Open Food Facts / USDA lookups into the shared catalog (insert-only)
drop policy if exists "Authenticated can cache shared API foods" on public.food_items;
create policy "Authenticated can cache shared API foods"
    on public.food_items
    for insert
    to authenticated
    with check (owner_user_id is null and source <> 0);

-- 4. Signed-in users can create, edit, and soft-delete their own private custom foods
drop policy if exists "Users can insert own custom foods" on public.food_items;
create policy "Users can insert own custom foods"
    on public.food_items
    for insert
    to authenticated
    with check (owner_user_id = auth.uid());

drop policy if exists "Users can update own custom foods" on public.food_items;
create policy "Users can update own custom foods"
    on public.food_items
    for update
    to authenticated
    using (owner_user_id = auth.uid())
    with check (owner_user_id = auth.uid());

drop policy if exists "Users can delete own custom foods" on public.food_items;
create policy "Users can delete own custom foods"
    on public.food_items
    for delete
    to authenticated
    using (owner_user_id = auth.uid());
