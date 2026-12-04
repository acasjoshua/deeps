alter table public.profiles
    add column if not exists avatar_path text;

alter table public.games
    add column if not exists sort_order integer not null default 0;

alter table public.categories
    add column if not exists sort_order integer not null default 0;

alter table public.run_splits
    add column if not exists sort_order integer not null default 0;

alter table public.run_mistakes
    add column if not exists sort_order integer not null default 0;

alter table public.strategies
    add column if not exists sort_order integer not null default 0;

insert into storage.buckets (id, name, public, file_size_limit, allowed_mime_types)
values (
    'avatars',
    'avatars',
    true,
    3145728,
    array['image/png', 'image/jpeg', 'image/webp']
)
on conflict (id) do update
set public = excluded.public,
    file_size_limit = excluded.file_size_limit,
    allowed_mime_types = excluded.allowed_mime_types;

create policy "Public can view profile pictures"
on storage.objects for select to anon, authenticated
using (bucket_id = 'avatars');

create policy "Users can upload their own profile pictures"
on storage.objects for insert to authenticated
with check (
    bucket_id = 'avatars'
    and (storage.foldername(name))[1] = (select auth.uid())::text
);

create policy "Users can update their own profile pictures"
on storage.objects for update to authenticated
using (
    bucket_id = 'avatars'
    and (storage.foldername(name))[1] = (select auth.uid())::text
)
with check (
    bucket_id = 'avatars'
    and (storage.foldername(name))[1] = (select auth.uid())::text
);

create policy "Users can delete their own profile pictures"
on storage.objects for delete to authenticated
using (
    bucket_id = 'avatars'
    and (storage.foldername(name))[1] = (select auth.uid())::text
);

create or replace function public.replace_user_progress(p_games jsonb)
returns void
language plpgsql
security invoker
set search_path = ''
as $$
declare
    v_user_id uuid := auth.uid();
    v_game jsonb;
    v_category jsonb;
    v_segment jsonb;
    v_run jsonb;
    v_split jsonb;
    v_mistake jsonb;
    v_strategy jsonb;
    v_game_id uuid;
    v_category_id uuid;
    v_run_id uuid;
    v_split_order integer;
    v_mistake_order integer;
    v_strategy_order integer;
begin
    if v_user_id is null then
        raise exception 'Sign in is required to sync game progress.';
    end if;

    if p_games is null or jsonb_typeof(p_games) <> 'array' then
        raise exception 'Game progress payload must be a JSON array.';
    end if;

    perform 1
    from public.profiles
    where id = v_user_id
    for update;

    if not found then
        raise exception 'User profile is missing; sign out and sign in again.';
    end if;

    delete from public.run_splits where user_id = v_user_id;
    delete from public.run_mistakes where user_id = v_user_id;
    delete from public.strategies where user_id = v_user_id;
    delete from public.runs where user_id = v_user_id;
    delete from public.segments where user_id = v_user_id;
    delete from public.categories where user_id = v_user_id;
    delete from public.games where user_id = v_user_id;

    for v_game in select value from jsonb_array_elements(p_games)
    loop
        v_game_id := (v_game ->> 'id')::uuid;
        insert into public.games (id, user_id, name, sort_order)
        values (
            v_game_id,
            v_user_id,
            v_game ->> 'name',
            coalesce((v_game ->> 'sortOrder')::integer, 0)
        );

        for v_category in
            select category_rows.value
            from jsonb_array_elements(coalesce(v_game -> 'categories', '[]'::jsonb))
                 with ordinality as category_rows(value, ordinal)
            order by category_rows.ordinal
        loop
            v_category_id := (v_category ->> 'id')::uuid;
            insert into public.categories (
                id, user_id, game_id, name, goal_time_ms, attempt_count, sort_order
            )
            values (
                v_category_id,
                v_user_id,
                v_game_id,
                v_category ->> 'name',
                nullif(v_category ->> 'goalTimeMs', '')::bigint,
                coalesce((v_category ->> 'attemptCount')::integer, 0),
                coalesce((v_category ->> 'sortOrder')::integer, 0)
            );

            for v_segment in
                select segment_rows.value
                from jsonb_array_elements(coalesce(v_category -> 'segments', '[]'::jsonb))
                     with ordinality as segment_rows(value, ordinal)
                order by segment_rows.ordinal
            loop
                insert into public.segments (
                    id, user_id, category_id, parent_id, name, icon_emoji,
                    notes, sort_order, goal_time_ms
                )
                values (
                    (v_segment ->> 'id')::uuid,
                    v_user_id,
                    v_category_id,
                    null,
                    v_segment ->> 'name',
                    v_segment ->> 'iconEmoji',
                    coalesce(v_segment ->> 'notes', ''),
                    coalesce((v_segment ->> 'sortOrder')::integer, 0),
                    nullif(v_segment ->> 'goalTimeMs', '')::bigint
                );
            end loop;

            for v_segment in
                select segment_rows.value
                from jsonb_array_elements(coalesce(v_category -> 'segments', '[]'::jsonb))
                     with ordinality as segment_rows(value, ordinal)
                order by segment_rows.ordinal
            loop
                if nullif(v_segment ->> 'parentId', '') is not null then
                    update public.segments
                    set parent_id = (v_segment ->> 'parentId')::uuid
                    where id = (v_segment ->> 'id')::uuid
                      and category_id = v_category_id
                      and user_id = v_user_id;
                end if;
            end loop;

            for v_run in
                select run_rows.value
                from jsonb_array_elements(coalesce(v_category -> 'runs', '[]'::jsonb))
                     with ordinality as run_rows(value, ordinal)
                order by run_rows.ordinal
            loop
                v_run_id := (v_run ->> 'id')::uuid;
                insert into public.runs (
                    id, user_id, category_id, started_at, completed,
                    reset_at_segment_index, notes, timing_method
                )
                values (
                    v_run_id,
                    v_user_id,
                    v_category_id,
                    (v_run ->> 'startedAt')::timestamptz,
                    coalesce((v_run ->> 'completed')::boolean, false),
                    coalesce((v_run ->> 'resetAtSegmentIndex')::integer, -1),
                    coalesce(v_run ->> 'notes', ''),
                    coalesce(v_run ->> 'timingMethod', 'real_time')
                );

                    v_split_order := 0;
                    for v_split in
                        select split_rows.value
                    from jsonb_array_elements(coalesce(v_run -> 'splits', '[]'::jsonb))
                         with ordinality as split_rows(value, ordinal)
                        order by split_rows.ordinal
                loop
                    insert into public.run_splits (
                        user_id, category_id, run_id, segment_id, duration_ms, is_gold, sort_order
                    )
                    values (
                        v_user_id,
                        v_category_id,
                        v_run_id,
                        (v_split ->> 'segmentId')::uuid,
                        (v_split ->> 'durationMs')::bigint,
                        coalesce((v_split ->> 'isGold')::boolean, false),
                        v_split_order
                    );
                        v_split_order := v_split_order + 1;
                end loop;

                    v_mistake_order := 0;
                    for v_mistake in
                        select mistake_rows.value
                        from jsonb_array_elements(coalesce(v_run -> 'mistakes', '[]'::jsonb))
                             with ordinality as mistake_rows(value, ordinal)
                        order by mistake_rows.ordinal
                loop
                    insert into public.run_mistakes (
                            user_id, category_id, run_id, segment_id, note, category, tags, seconds_lost, sort_order
                    )
                    values (
                        v_user_id,
                        v_category_id,
                        v_run_id,
                        (v_mistake ->> 'segmentId')::uuid,
                        coalesce(v_mistake ->> 'note', ''),
                        coalesce(v_mistake ->> 'category', ''),
                        array(
                            select jsonb_array_elements_text(coalesce(v_mistake -> 'tags', '[]'::jsonb))
                        ),
                        coalesce((v_mistake ->> 'secondsLost')::numeric, 0),
                        v_mistake_order
                    );
                    v_mistake_order := v_mistake_order + 1;
                end loop;
            end loop;

            v_strategy_order := 0;
            for v_strategy in
                select strategy_rows.value
                from jsonb_array_elements(coalesce(v_category -> 'strategies', '[]'::jsonb))
                     with ordinality as strategy_rows(value, ordinal)
                order by strategy_rows.ordinal
            loop
                insert into public.strategies (
                    id, user_id, category_id, segment_id, title, notes, is_active, sort_order
                )
                values (
                    (v_strategy ->> 'id')::uuid,
                    v_user_id,
                    v_category_id,
                    nullif(v_strategy ->> 'segmentId', '')::uuid,
                    v_strategy ->> 'title',
                    coalesce(v_strategy ->> 'notes', ''),
                    coalesce((v_strategy ->> 'isActive')::boolean, false),
                    v_strategy_order
                );
                v_strategy_order := v_strategy_order + 1;
            end loop;
        end loop;
    end loop;
end;
$$;

revoke all on function public.replace_user_progress(jsonb) from public, anon;
grant execute on function public.replace_user_progress(jsonb) to authenticated;
