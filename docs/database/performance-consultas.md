# Performance de consultas — medições e decisões

Medido em PostgreSQL 16 com RLS ligado e a role `app_user` (a mesma da aplicação), sobre
300 mil publicações: um escritório grande (150 mil) e um pequeno. 23 consultas equivalentes ao
SQL que o EF Core gera (capturado do log), melhor de 3 execuções, `EXPLAIN (ANALYZE, BUFFERS)`.

## O que foi feito (migrations `OtimizaIndicesConsultas` + SQL 020)

| Mudança | Efeito medido |
|---|---|
| Listas já na ordem da tela: `(tenant_id, published_on DESC, captured_at DESC)` parcial `NOT is_deleted` | elimina o Sort; página 1 em ~0,1 ms |
| Lista por situação com `INCLUDE (is_read)` | contadores do painel em *Index Only Scan*: **198 ms → ~25 ms** no escritório grande |
| Responsável e cliente com a data no índice | `pub_responsavel_pendentes` 0,06 ms (a versão sem data regredia para 4 ms) |
| Alertas: `(tenant, user, created_at DESC)` e parcial de não lidos | ~**220×** mais rápido |
| Lançamentos: `(tenant, tipo, status) INCLUDE (valor)` | totais sem tocar na tabela (11 ms em 150 mil linhas, 0,97 ms no pequeno) |
| Processos: `(tenant, status, area, created_at DESC)` | lista ~**60×** mais rápida |
| Remoção de 5 índices B-tree redundantes e dos 3 GIN + `search_vector` não usados | inserir 30 mil linhas **7,07 s → 1,07 s**; índices **425 → 243 MB** |

Todos os índices novos são parciais em `is_deleted = false` porque o filtro global do EF
(soft delete) sempre o aplica; isso os mantém menores.

## Achado importante: GIN trigram não acelera `LIKE '%x%'` sob RLS

`textlike` (e `texticlike`) **não são leakproof**. Com uma política de RLS ativa, o Postgres só
aplica como condição de índice operadores leakproof antes da política — caso contrário a
função poderia vazar linhas de outro tenant por efeito colateral (erro, tempo). Resultado: para
`app_user` o plano ignora o índice `gin_trgm_ops` (testado com fragmento selectivo: Parallel Seq
Scan / varredura pelo índice do tenant, ~170–330 ms em 150 mil linhas), embora para o superuser o
mesmo índice responda em 1,3 ms. Por isso **não** se criou trigram em `cnj_digits`.
Caminhos se a busca por fragmento virar gargalo: busca por prefixo/igualdade (`text_pattern_ops`),
função `SECURITY DEFINER` que já recebe o tenant, ou marcar o operador como leakproof (decisão de
segurança, exige superuser — não recomendado sem revisão).

## Recomendações no lado do EF Core (NÃO medidas ainda — validar antes de adotar)

1. **Listas**: projetar para um DTO sem `raw_content` (texto de dezenas de KB) em vez de carregar
   a entidade inteira; `AsNoTracking()` em toda consulta de leitura.
2. **Paginação**: `OFFSET` fica caro em páginas profundas (`pub_lista_todas_pag200` = 7,9 ms no
   pequeno); *keyset* `(published_on, captured_at) < (@a, @b)` usa o mesmo índice sem custo extra.
3. **Contagem por página**: `COUNT(*)` a cada página; cachear ou devolver "tem mais" em vez do total.
4. **`SET app.current_tenant` por abertura de conexão**: medido na seção acima (vazamento com
   pooler em modo transaction; custo de uma ida e volta por requisição).
5. **Filtro de tenant `($1 OR tenant_id=$2) AND tenant_id=$3`**: o `OR $1` pode gerar plano genérico
   ruim com *auto-prepare* do Npgsql; avaliar `Max Auto Prepare` baixo ou consultas compiladas só
   para os caminhos quentes (contadores, sino de alertas).
6. `ExecuteUpdate`/`ExecuteDelete` para operações em massa (ex.: marcar todos os alertas como lidos).

## PgBouncer / pooler em modo transaction (MEDIDO)

O `TenantContextInterceptor` aplica o tenant com `SET app.current_tenant` (escopo de **sessão**) a
cada abertura de conexão. Testado com PgBouncer 1.22 em `pool_mode = transaction`:

**1. Vazamento entre tenants (falha de segurança).** Com a conexão de servidor compartilhada, um
cliente que nunca definiu tenant leu as 149.713 linhas do tenant1 definido por outro cliente; o
cliente seguinte (tenant7) deixou o valor dele para o próximo. O interceptor também *pula* o `SET`
quando não há tenant (`HasTenant == false`), então uma requisição sem tenant herda o do anterior —
exatamente o caso em que o RLS deveria falhar fechado. **Não use pooler em modo transaction
(PgBouncer, Supavisor/Supabase porta 6543) com o interceptor como está.** Hoje o repositório não
configura nenhum pooler externo (só o pool do Npgsql, que reseta a sessão ao devolver a conexão),
então o risco é de configuração futura.

**2. Alternativa segura.** `set_config('app.current_tenant', '<guid>', true)` dentro de uma
transação (escopo local): ao `COMMIT` o valor some, e um cliente seguinte sem tenant enxerga 0 linhas
(RLS falha fechado). Verificado no mesmo PgBouncer.

**3. Custo (pgbench, 8 clientes, localhost, consulta de ~0,1 ms; 2 rodadas, resultados estáveis):**

| Variante | Latência média | Throughput |
|---|---|---|
| Tenant fixo na conexão (referência, sem custo de tenant) | 0,44–0,49 ms | 16–18 mil tps |
| `SET` por requisição, 2 mensagens (**como hoje**) | 0,77–0,82 ms | ~10 mil tps |
| `SET` por requisição, 1 mensagem | 0,51 ms | ~15,7 mil tps |
| Transação + `set_config` local, 4 mensagens (o que o EF faria nas leituras) | 1,36 ms | 5,9 mil tps |
| Transação + `set_config` local, 1 mensagem, direto | 0,51–0,53 ms | ~15,5 mil tps |
| Idem via PgBouncer (1 mensagem) | 0,86 ms | ~9,2 mil tps |
| PgBouncer, 4 mensagens | 2,13 ms | 3,8 mil tps |

Leitura: o custo do `SET` de hoje é **uma ida e volta de rede extra por requisição** (~0,3 ms em
localhost; em nuvem, com RTT de 1–2 ms entre app e banco, é ~1 RTT por requisição). Mandar tudo numa
mensagem elimina quase todo o custo, mas o EF não faz isso nativamente: leituras teriam de ganhar uma
transação explícita (BEGIN + set_config + COMMIT = 3 idas e voltas extras, 1,36 ms), e o modo
extended do pgbench rejeitou a mensagem múltipla (limite do protocolo, vale para o Npgsql também).

**Recomendação:** (a) manter conexão direta + pool do Npgsql (já mede melhor e é seguro); (b) se
for preciso um pooler por limite de conexões no Postgres, usar **modo session**, não transaction;
(c) **já aplicado:** sem tenant, o interceptor agora faz `RESET app.current_tenant` em vez de pular
o `SET` (teste `Rls_WhenSessionIsNotResetBetweenClients_...`, que falha sem a correção); o
middleware não nega a requisição porque os handlers já recusam `TenantId` nulo e rotas anônimas
(login, cadastro) legitimamente não têm tenant. Se um dia o modo transaction for obrigatório, falta
migrar para `set_config(..., true)` em transação (custo medido acima); (d) ideia não testada para economizar o round-trip hoje: prefixar o primeiro comando
da conexão com o `SET` numa mensagem só (precisa validar como o Npgsql lê o resultado de um comando
sem linhas à frente do `SELECT`).

## Reproduzir

Harness e seed ficaram fora do repositório (escopo de medição). A receita: popular com
`generate_series`, rodar como `app_user` com `SET app.current_tenant`, e comparar planos antes/depois.
