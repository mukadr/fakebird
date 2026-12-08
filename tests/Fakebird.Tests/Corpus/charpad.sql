-- CHAR(n) values made by merging strings of different lengths (UNION, CASE, COALESCE, IIF) hold n characters, blank
-- padded, inside the engine too: in INSERT ... SELECT, derived tables, ||, CHAR_LENGTH. DECODE and simple CASE keep
-- the value's own length, and MAXVALUE/MINVALUE size the result from the arguments.
-- @setup
create table classificacao (cod_classificacao integer not null primary key, cod_tipoclassificacao integer, descricaoclasse varchar(30), descricao varchar(100));
create table t (id integer not null primary key, v varchar(20), c char(6));
create table w (id integer not null primary key, s varchar(4));
insert into w values (1, 'AB');
insert into w values (2, 'ABCD');
insert into w values (3, null);
-- @case
insert into classificacao (cod_classificacao, cod_tipoclassificacao, descricaoclasse, descricao) select 1, 2, 'SEGMENTO', 'LENTES TESTE' from rdb$database union all select 2, 2, 'SEGMENTO', 'BAZAR TESTE' from rdb$database union all select 3, 2, 'SEGMENTO', 'RELOGIOS TESTE' from rdb$database union all select 4, 2, 'MARCA', 'MARCA TESTE' from rdb$database
-- @case
select cod_classificacao, '[' || descricaoclasse || ']' as classe, '[' || descricao || ']' as d, char_length(descricao) as n from classificacao order by 1
-- @case
select x, char_length(x) as n, '[' || x || ']' as b from (select 'AB' as x from rdb$database union all select 'ABCD' from rdb$database)
-- @case
select x, char_length(x) as n from (select 'AB' as x from rdb$database union select 'ABCD' from rdb$database union select 'AB  ' from rdb$database) order by 1
-- @case
select '[' || (case when 1 = 1 then 'AB' else 'ABCD' end) || ']' as x, char_length(case when 1 = 1 then 'AB' else 'ABCD' end) as n from rdb$database
-- @case
select '[' || (case when 1 = 0 then 'ABCD' end) || ']' as x from rdb$database
-- @case
select '[' || coalesce(null, 'AB', 'ABCD') || ']' as x, char_length(coalesce('AB', 'ABCD')) as n from rdb$database
-- @case
select '[' || iif(1 = 1, 'AB', 'ABCD') || ']' as x, '[' || iif(1 = 1, '', ',') || ']' as y from rdb$database
-- @case
select '[' || (case 1 when 1 then 'AB' else 'ABCD' end) || ']' as x, '[' || decode(1, 1, 'AB', 'ABCD') || ']' as y from rdb$database
-- @case
select '[' || maxvalue('AB', 'A') || ']' as x, '[' || minvalue('ABCD', 'AB') || ']' as y from rdb$database
-- @case
select '[' || cast('AB' as char(4)) || ']' as x from rdb$database
-- @case
select id, '[' || coalesce(s, 'XYZ') || ']' as x, '[' || (case when id = 1 then s else 'ABC' end) || ']' as y from w order by id
-- @case
select id, '[' || lag(s, 1, 'Z') over (order by id) || ']' as x from w order by id
-- @case
insert into t (id, v, c) select 1, case when 1 = 1 then 'AB' else 'ABCD' end, 'X' from rdb$database
-- @case
insert into t (id, v, c) select 2, coalesce(null, 'AB', 'ABCD'), iif(1 = 0, 'ABCDEFG', 'X') from rdb$database
-- @case
insert into t (id, v, c) select 3, x, x from (select 'AB' as x from rdb$database union all select 'ABCDEFGH' from rdb$database) where x = 'AB'
-- @case
select id, '[' || v || ']' as v, char_length(v) as n, '[' || c || ']' as c from t order by id
-- @case
select '[' || x || ']' as b from (select 'AB' as x from rdb$database union all select 'ABCD' from rdb$database) where x = 'AB  '
