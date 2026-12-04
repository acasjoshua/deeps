create table public.profiles (
    id uuid primary key references auth.users (id) on delete cascade,
    display_name text,
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now()
);

create table public.game_catalog (
    id uuid primary key default gen_random_uuid(),
    slug text not null unique,
    title text not null check (length(btrim(title)) > 0),
    platform text,
    created_at timestamptz not null default now()
);

insert into public.game_catalog (id, slug, title, platform)
values (
    '00000000-0000-4000-8000-000000000001',
    'bookworm-adventures',
    'Bookworm Adventures',
    null
);

create table public.games (
    id uuid primary key default gen_random_uuid(),
    user_id uuid not null references auth.users (id) on delete cascade,
    catalog_game_id uuid references public.game_catalog (id) on delete set null,
    name text not null check (length(btrim(name)) > 0),
    platform text,
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now(),
    unique (user_id, id)
);

create table public.categories (
    id uuid primary key default gen_random_uuid(),
    user_id uuid not null references auth.users (id) on delete cascade,
    game_id uuid not null,
    name text not null check (length(btrim(name)) > 0),
    goal_time_ms bigint check (goal_time_ms is null or goal_time_ms >= 0),
    attempt_count integer not null default 0 check (attempt_count >= 0),
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now(),
    unique (user_id, id),
    unique (user_id, game_id, id),
    foreign key (user_id, game_id)
        references public.games (user_id, id) on delete cascade
);

create table public.segments (
    id uuid primary key default gen_random_uuid(),
    user_id uuid not null references auth.users (id) on delete cascade,
    category_id uuid not null,
    parent_id uuid references public.segments (id) on delete set null,
    name text not null check (length(btrim(name)) > 0),
    icon_emoji text,
    notes text not null default '',
    sort_order integer not null default 0,
    goal_time_ms bigint check (goal_time_ms is null or goal_time_ms >= 0),
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now(),
    unique (user_id, id),
    unique (user_id, category_id, id),
    foreign key (user_id, category_id)
        references public.categories (user_id, id) on delete cascade
);

create table public.runs (
    id uuid primary key default gen_random_uuid(),
    user_id uuid not null references auth.users (id) on delete cascade,
    category_id uuid not null,
    started_at timestamptz not null default now(),
    completed boolean not null default false,
    reset_at_segment_index integer not null default -1,
    notes text not null default '',
    timing_method text not null default 'real_time'
        check (timing_method in ('real_time', 'game_time')),
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now(),
    unique (user_id, id),
    unique (user_id, category_id, id),
    foreign key (user_id, category_id)
        references public.categories (user_id, id) on delete cascade
);

create table public.run_splits (
    user_id uuid not null references auth.users (id) on delete cascade,
    category_id uuid not null,
    run_id uuid not null,
    segment_id uuid not null,
    duration_ms bigint not null check (duration_ms >= 0),
    is_gold boolean not null default false,
    sort_order integer not null default 0,
    created_at timestamptz not null default now(),
    primary key (user_id, run_id, segment_id),
    foreign key (user_id, category_id, run_id)
        references public.runs (user_id, category_id, id) on delete cascade,
    foreign key (user_id, category_id, segment_id)
        references public.segments (user_id, category_id, id) on delete restrict
);

create table public.run_mistakes (
    id uuid primary key default gen_random_uuid(),
    user_id uuid not null references auth.users (id) on delete cascade,
    category_id uuid not null,
    run_id uuid not null,
    segment_id uuid not null,
    note text not null default '',
    category text not null default '',
    tags text[] not null default '{}',
    seconds_lost numeric(12, 3) not null default 0 check (seconds_lost >= 0),
    sort_order integer not null default 0,
    created_at timestamptz not null default now(),
    foreign key (user_id, category_id, run_id)
        references public.runs (user_id, category_id, id) on delete cascade,
    foreign key (user_id, category_id, segment_id)
        references public.segments (user_id, category_id, id) on delete restrict
);

create table public.strategies (
    id uuid primary key default gen_random_uuid(),
    user_id uuid not null references auth.users (id) on delete cascade,
    category_id uuid not null,
    segment_id uuid,
    title text not null check (length(btrim(title)) > 0),
    notes text not null default '',
    is_active boolean not null default false,
    sort_order integer not null default 0,
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now(),
    foreign key (user_id, category_id)
        references public.categories (user_id, id) on delete cascade,
    foreign key (user_id, category_id, segment_id)
        references public.segments (user_id, category_id, id) on delete cascade
);

create index games_user_id_idx on public.games (user_id);
create index categories_user_game_idx on public.categories (user_id, game_id);
create index segments_user_category_order_idx on public.segments (user_id, category_id, sort_order);
create index runs_user_category_started_idx on public.runs (user_id, category_id, started_at desc);
create index run_splits_user_segment_idx on public.run_splits (user_id, segment_id);
create index run_mistakes_user_category_idx on public.run_mistakes (user_id, category_id);
create index strategies_user_category_idx on public.strategies (user_id, category_id);

create function public.set_updated_at()
returns trigger
language plpgsql
set search_path = ''
as $$
begin
    new.updated_at = now();
    return new;
end;
$$;

create trigger profiles_set_updated_at
before update on public.profiles
for each row execute function public.set_updated_at();

create trigger games_set_updated_at
before update on public.games
for each row execute function public.set_updated_at();

create trigger categories_set_updated_at
before update on public.categories
for each row execute function public.set_updated_at();

create trigger segments_set_updated_at
before update on public.segments
for each row execute function public.set_updated_at();

create trigger runs_set_updated_at
before update on public.runs
for each row execute function public.set_updated_at();

create trigger strategies_set_updated_at
before update on public.strategies
for each row execute function public.set_updated_at();

create function public.create_profile_for_new_user()
returns trigger
language plpgsql
security definer
set search_path = ''
as $$
begin
    insert into public.profiles (id, display_name)
    values (
        new.id,
        nullif(btrim(new.raw_user_meta_data ->> 'display_name'), '')
    )
    on conflict (id) do nothing;
    return new;
end;
$$;

create trigger on_auth_user_created
after insert on auth.users
for each row execute function public.create_profile_for_new_user();

insert into public.profiles (id, display_name)
select
    users.id,
    nullif(btrim(users.raw_user_meta_data ->> 'display_name'), '')
from auth.users as users
on conflict (id) do nothing;

alter table public.profiles enable row level security;
alter table public.game_catalog enable row level security;
alter table public.games enable row level security;
alter table public.categories enable row level security;
alter table public.segments enable row level security;
alter table public.runs enable row level security;
alter table public.run_splits enable row level security;
alter table public.run_mistakes enable row level security;
alter table public.strategies enable row level security;

create policy "Users can read their own profile"
on public.profiles for select to authenticated
using ((select auth.uid()) = id);

create policy "Users can update their own profile"
on public.profiles for update to authenticated
using ((select auth.uid()) = id)
with check ((select auth.uid()) = id);

create policy "Anyone can read the game catalog"
on public.game_catalog for select to anon, authenticated
using (true);

create policy "Users can manage their own games"
on public.games for all to authenticated
using ((select auth.uid()) = user_id)
with check ((select auth.uid()) = user_id);

create policy "Users can manage their own categories"
on public.categories for all to authenticated
using ((select auth.uid()) = user_id)
with check ((select auth.uid()) = user_id);

create policy "Users can manage their own segments"
on public.segments for all to authenticated
using ((select auth.uid()) = user_id)
with check ((select auth.uid()) = user_id);

create policy "Users can manage their own runs"
on public.runs for all to authenticated
using ((select auth.uid()) = user_id)
with check ((select auth.uid()) = user_id);

create policy "Users can manage their own run splits"
on public.run_splits for all to authenticated
using ((select auth.uid()) = user_id)
with check ((select auth.uid()) = user_id);

create policy "Users can manage their own run mistakes"
on public.run_mistakes for all to authenticated
using ((select auth.uid()) = user_id)
with check ((select auth.uid()) = user_id);

create policy "Users can manage their own strategies"
on public.strategies for all to authenticated
using ((select auth.uid()) = user_id)
with check ((select auth.uid()) = user_id);

revoke all on public.profiles, public.games, public.categories, public.segments,
    public.runs, public.run_splits, public.run_mistakes, public.strategies
from anon, authenticated;

grant select, update on public.profiles to authenticated;
grant select, insert, update, delete on public.games, public.categories,
    public.segments, public.runs, public.run_splits, public.run_mistakes,
    public.strategies to authenticated;
grant select on public.game_catalog to anon, authenticated;
