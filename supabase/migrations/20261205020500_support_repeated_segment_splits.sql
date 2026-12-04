alter table public.run_splits
    drop constraint if exists run_splits_pkey;

with ordered_splits as (
    select
        ctid,
        row_number() over (
            partition by user_id, run_id
            order by sort_order, created_at, segment_id
        ) - 1 as new_sort_order
    from public.run_splits
)
update public.run_splits as splits
set sort_order = ordered_splits.new_sort_order
from ordered_splits
where splits.ctid = ordered_splits.ctid;

alter table public.run_splits
    add constraint run_splits_pkey primary key (user_id, run_id, sort_order);
