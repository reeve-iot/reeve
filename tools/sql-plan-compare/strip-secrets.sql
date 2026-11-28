create function pg_temp.secret_key(k text) returns boolean language sql immutable as
$$ select k ~* '(secret|token|passw(or)?d|api[-_]?key|private[-_]?key|credential|authorization)' $$;

create function pg_temp.safe_jsonb(t text) returns jsonb language plpgsql as
$$
begin
  if t is null or left(ltrim(t), 1) not in ('{', '[') then return null; end if;
  return t::jsonb;
exception when others then return null;
end
$$;

create function pg_temp.empty_value(v jsonb) returns boolean language sql immutable as
$$ select v is null or v in ('null'::jsonb, '""'::jsonb, '{}'::jsonb, '[]'::jsonb) $$;

create function pg_temp.has_secret(j jsonb) returns boolean language plpgsql as
$$
declare k text; v jsonb;
begin
  if jsonb_typeof(j) = 'object' then
    for k, v in select * from jsonb_each(j) loop
      if (pg_temp.secret_key(k) and not pg_temp.empty_value(v)) or pg_temp.has_secret(v) then return true; end if;
    end loop;
  elsif jsonb_typeof(j) = 'array' then
    for v in select * from jsonb_array_elements(j) loop
      if pg_temp.has_secret(v) then return true; end if;
    end loop;
  end if;
  return false;
end
$$;

create function pg_temp.strip_secrets(j jsonb) returns jsonb language plpgsql as
$$
declare k text; v jsonb; r jsonb;
begin
  if jsonb_typeof(j) = 'object' then
    r := '{}'::jsonb;
    for k, v in select * from jsonb_each(j) loop
      if not pg_temp.secret_key(k) then r := r || jsonb_build_object(k, pg_temp.strip_secrets(v)); end if;
    end loop;
    return r;
  elsif jsonb_typeof(j) = 'array' then
    return coalesce((select jsonb_agg(pg_temp.strip_secrets(e)) from jsonb_array_elements(j) e), '[]'::jsonb);
  end if;
  return j;
end
$$;

create temp table json_columns as
select n.nspname as schema_name, c.relname as table_name, a.attname as column_name, a.atttypid::regtype::text as type_name,
       exists (select 1 from timescaledb_information.hypertables h
               where h.hypertable_schema = n.nspname and h.hypertable_name = c.relname) as is_hypertable
from pg_attribute a
join pg_class c on c.oid = a.attrelid and c.relkind in ('r', 'p')
join pg_namespace n on n.oid = c.relnamespace
where a.attnum > 0 and not a.attisdropped
  and n.nspname !~ '^(pg_|information_schema|_timescaledb|timescaledb)'
  and a.attgenerated = ''
  and a.atttypid in ('json'::regtype, 'jsonb'::regtype, 'text'::regtype, 'varchar'::regtype, 'bpchar'::regtype);

do $$
declare c record; n bigint; total bigint := 0;
begin
  for c in select * from json_columns where not is_hypertable loop
    execute format('update %I.%I set %I = pg_temp.strip_secrets(%I::text::jsonb)::%s where pg_temp.has_secret(pg_temp.safe_jsonb(%I::text))',
                   c.schema_name, c.table_name, c.column_name, c.column_name, c.type_name, c.column_name);
    get diagnostics n = row_count;
    if n > 0 then
      raise notice 'stripped secret keys from % rows of %.%.%', n, c.schema_name, c.table_name, c.column_name;
      total := total + n;
    end if;
  end loop;
  raise notice 'secret strip: % rows changed', total;
end
$$;

do $$
declare c record; n bigint; bad text := '';
begin
  for c in select * from json_columns loop
    execute format('select count(*) from %I.%I where pg_temp.has_secret(pg_temp.safe_jsonb(%I::text))',
                   c.schema_name, c.table_name, c.column_name) into n;
    if n > 0 then bad := bad || format(E'\n  %s.%s.%s: %s rows with a secret-shaped key', c.schema_name, c.table_name, c.column_name, n); end if;
  end loop;
  for c in select n2.nspname as schema_name, cl.relname as table_name, a.attname as column_name
           from pg_attribute a
           join pg_class cl on cl.oid = a.attrelid and cl.relkind in ('r', 'p')
           join pg_namespace n2 on n2.oid = cl.relnamespace
           where a.attnum > 0 and not a.attisdropped and n2.nspname !~ '^(pg_|information_schema|_timescaledb|timescaledb)'
             and a.atttypid in ('text'::regtype, 'varchar'::regtype, 'bpchar'::regtype, 'bytea'::regtype)
             and pg_temp.secret_key(a.attname) loop
    execute format('select count(*) from %I.%I where %I is not null and %I::text not in ('''', ''\x'')',
                   c.schema_name, c.table_name, c.column_name, c.column_name) into n;
    if n > 0 then bad := bad || format(E'\n  %s.%s.%s: %s non-empty values', c.schema_name, c.table_name, c.column_name, n); end if;
  end loop;
  if bad <> '' then raise exception 'secret guard failed:%', bad; end if;
  raise notice 'secret guard: clean';
end
$$;

select format('vacuum full %I.%I', schema_name, table_name) from (select distinct schema_name, table_name from json_columns where not is_hypertable) t \gexec
checkpoint;
