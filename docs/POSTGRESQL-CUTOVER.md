# Corte operacional do Azure SQL para o Supabase

Este procedimento depende de autorização específica para o corte. Até lá, o Azure SQL continua sendo a origem oficial e o Supabase contém dados de ensaio. Consulte a [preparação da migração](POSTGRESQL-MIGRATION.md), o [runbook de deploy](DEPLOYMENT.md) e os [procedimentos de recuperação](DISASTER-RECOVERY.md).

## 1. Preparar a janela

1. Indique um responsável pela execução, outro pela conferência e um prazo para abortar antes de reabrir as escritas. Registre horários em UTC e combine a comunicação de manutenção com os administradores.
2. Feche os PRs de backend e frontend e registre os SHAs completos aprovados, assim como o SHA e o deploy SQL Server que servirão de retorno. Exija CI verde, auditorias NuGet e npm, build Release, os 165 testes do backend com PostgreSQL descartável e os 52 do frontend. Confira o artefato Docker, sem console administrativo, e mantenha os scripts de cortes anteriores fora dos PRs.
3. Confirme no painel do Render que o **Auto-Deploy está Off** para API e site, que o deploy é manual e que o SHA anterior continua disponível. Verifique a semântica da tela de variáveis. Use a opção de salvar sem publicar quando estiver disponível. A API candidata e o frontend devem manter os contratos já usados em produção.
4. No Azure, confirme pelo portal a retenção PITR, o ponto restaurável mais recente, a migração SQL Server aplicada, o espaço disponível para a exportação e a evidência do ensaio de restauração. Valide a credencial temporária de leitura nas dez tabelas. Registre como recuperar a configuração anterior do Render pelo cofre. No Supabase, confirme o mecanismo aprovado para recuperar a base a partir dos artefatos protegidos e o espaço disponível, inclusive para recibos permanentes.
5. Confira projeto, **região primária** no painel, região do Session Pooler, banco, porta 5432, certificado CA, Data API desativada, roles efetivas e schema. Registre o valor de **Pool Size** em Database Settings, o tipo de compute e os limites do Render. Para a API, mantenha o limite inicial de quatro **por pool Npgsql** e considere que readiness, escrita dedicada e sobreposição de instâncias podem ter pools próprios. Reconfirme o arquivo de CA na imagem/secret file e o caminho absoluto acessível ao usuário do contêiner.
6. Prepare uma barreira independente do binário para suspender a API. Uma página de manutenção no site sozinha deixa abas antigas e chamadas diretas aptas a escrever. Prefira bloquear todo o tráfego da API no ingresso já autorizado ou suspendê-la durante a janela. Para testar com o serviço iniciado, restrinja o acesso público por um mecanismo verificado e mantenha os smoke tests de leitura. Se não houver barreira comprovada, mantenha o serviço inacessível até decidir a liberação.

## 2. Congelar e extrair a origem

1. Feche o ingresso para novas escritas, incluindo chamadas diretas à API, clientes em cache, cadastro, sessão com lockout, uploads e rotas administrativas. Drene as requisições aceitas, incluindo comunicação com o Cloudinary e callbacks de compactação. Termine os processos anteriores e suspenda integrações e jobs. Use DMVs e logs por operador autorizado para confirmar ausência de transações pendentes, uploads e processos escrevendo. Um upload pode produzir efeitos fora do banco antes de tentar gravar a referência. A barreira de ingresso e a drenagem vêm antes da barreira SQL.
2. Verifique com as conexões reais as identidades indicadas abaixo. Registre grants, denies, propriedade e memberships antes da mudança. Com autorização da janela, aplique a barreira adicional ao principal restrito do Azure, confirme permissões efetivas nas dez tabelas e mantenha a origem congelada durante a transição. Uma credencial administrativa antiga do Azure ainda não rotacionada pode contornar esse isolamento. Confirme onde ela é usada, prepare a recuperação no cofre e revogue ou rotacione conforme aprovação específica. Se a credencial continuar com acesso de escrita disponível a um escritor não controlado, a origem permanece em NO-GO.
3. Confirme isolamento `SNAPSHOT` habilitado e gere um novo diretório fora do Git, criptografado e com ACL restrita. Injete `CDB_EXPORT_SQLSERVER` no processo PowerShell via cofre seguro. Execute da raiz do repositório:

   ```powershell
   .\scripts\Export-SqlServerCatalog.ps1 -SourceDatabase DistribuidoraDB -OutputDirectory <DIRETORIO_NOVO_PROTEGIDO>
   ```

4. Confira os dez CSVs, `counts.json`, `manifest.json` e `import.sql`. Registre em local restrito SHA-256 dos arquivos, horário, identidade e contagens. O manifesto v2 inclui as quatro identidades, o máximo das linhas vivas, os IDs históricos encontrados e o próximo ID calculado. Confira integridade referencial, escala monetária, dados do Identity, URLs/PublicIds, recibos e tombstones. Os logs de erros de carga também exigem proteção.

### Identidades e barreiras de escrita

| Sessão | Verificação e acesso esperado |
|---|---|
| Azure API | `SELECT DB_NAME(), ORIGINAL_LOGIN(), USER_NAME();` Confirme o usuário restrito da API e ausência de propriedade ou acesso administrativo. |
| Azure exportação | Mesma consulta; confirme que é o login de leitura autorizado e que tem `SELECT` e visibilidade dos metadados nas dez tabelas. |
| PostgreSQL carga | `SELECT current_database(), session_user, current_user;` Confira projeto pelo Session Pooler, CA e role proprietária de carga aprovada. |
| PostgreSQL runtime | Mesma consulta; confirme `cdb_api`, `VerifyFull`, DML mínimo e ausência de propriedade, DDL e `DELETE` em recibos. |
| PostgreSQL auditoria | Mesma consulta; use identidade autorizada com `SELECT` nas dez tabelas e metadados das sequências. Execute a conferência em transação de leitura. |

Exemplos para revisão na janela. Ajuste os nomes aos principais efetivos. Execute como operador autorizado após drenar:

```sql
-- Azure SQL, para uma identidade de runtime dedicada.
DENY INSERT, UPDATE, DELETE ON SCHEMA::dbo TO [cdb_app];
-- Na sessão da API, repita por tabela e operação. Todos os testes devem retornar 0.
SELECT HAS_PERMS_BY_NAME('dbo.CatalogIdempotency','OBJECT','UPDATE');
```

```sql
-- PostgreSQL, proteção adicional enquanto o ingresso continua fechado.
REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON ALL TABLES IN SCHEMA catalog FROM cdb_api;
REVOKE USAGE, UPDATE ON ALL SEQUENCES IN SCHEMA catalog FROM cdb_api;
-- Na sessão da API, repita por tabela e operação. Todos os testes devem retornar false.
SELECT has_table_privilege(current_user, 'catalog."CatalogIdempotency"', 'UPDATE');
```

Confira acessos herdados, `PUBLIC`, propriedade e privilégios por coluna ou sequência. Bloqueie também caminhos indiretos, como procedimentos com privilégios elevados. Aplique a barreira às dez tabelas, inclusive Identity e recibos, em vez de limitar aos endpoints de criação. Restaure o conjunto exato de privilégios capturado antes da barreira após autorização, preservando o bloqueio de exclusão de recibos. No Azure, retire apenas a negação que a janela introduziu, com os grants anteriores conferidos. Uma sessão que reteve transação anterior invalida a evidência de drenagem.

## 3. Substituir o snapshot de ensaio

1. Verifique novamente a identidade TLS do destino, a migration `20261209183435_InitialPostgreSql` em `public."__EFMigrationsHistory"`, a ausência de migrações pendentes e o perfil dos dados conhecidos de ensaio. Inventarie os recibos criados nos testes. Preserve uma cópia protegida do destino de ensaio ou um artefato verificável para reconstituí-lo. Se houver qualquer indício de dados oficiais, interrompa.
2. Obtenha confirmação para limpar exclusivamente as dez tabelas de ensaio no schema `catalog`. Com backend desligado e nenhuma sessão escritora, execute a limpeza revisada com a role proprietária autorizada e lista explícita de tabelas. Evite `CASCADE` e preserve o schema, ACLs e histórico do EF. Prefira incorporar a limpeza e a carga na **mesma** transação do `import.sql`, usando uma cópia revisada do script e mantendo as verificações de destino, as constraints e a proteção contra destino incorreto. Não execute a limpeza como `cdb_api`. Para carregar com `cdb_import`, ensaie privilégios temporários de carga e resolva separadamente a propriedade exigida por `ALTER TABLE … RESTART`. Revogue os grants ao encerrar.
3. Confira os quatro comandos `ALTER TABLE … ALTER COLUMN "Id" RESTART WITH …` gerados antes do único `COMMIT`. Esse reinício da sequência de identidade é transacional. O exportador escolhe o maior entre 1, o máximo das linhas vivas mais um, o maior ID identificado nos recibos mais um e o próximo valor da identidade de origem. Uma identidade sem valor gerado usa o seed observado. Uma identidade usada considera o maior valor atual/gerado mais o incremento. A sequência PostgreSQL segue o incremento do schema após a primeira inserção. O exportador recusa identidade incompatível ou próximo valor superior ao limite de `integer`. Confira as quatro sequências sem consumir IDs. [Sequências PostgreSQL](https://www.postgresql.org/docs/17/sql-altersequence.html)
4. Revise a cópia com uma segunda pessoa, gere novo SHA-256 e ensaie em PostgreSQL descartável. Com os CSVs validados no diretório protegido, o processo `psql` deve receber `PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER`, `PGSSLMODE=verify-full` e `PGSSLROOTCERT` pelo ambiente e a senha por mecanismo protegido. Execute somente após o aceite da janela:

   ```powershell
   psql -X -v ON_ERROR_STOP=1 -v target_db=postgres -v target_role=<ROLE_EFETIVA_AUTORIZADA> -f import-corte-revisado.sql
   ```

5. Se houver erro ou perda de confirmação do commit, mantenha a barreira e verifique o destino com nova conexão de leitura. Confira contagens, manifesto, conteúdo e estado das sequências sem chamar `nextval`. Decida pelo cenário observado. Não repita uma importação com resultado inconclusivo nem rode DDL adicional para forçar a carga.

O exportador consulta `sys.identity_columns` e `IDENT_CURRENT` no início e no fim da leitura em `SNAPSHOT`. Os metadados de identidade não oferecem a mesma visão versionada das linhas. A dupla leitura detecta alterações observadas, mas não comprova sozinha a ausência de concorrência, `TRUNCATE` ou reseeds prévios. Um tombstone antigo ou de lote acima do limite pode não guardar seus IDs. O manifesto contabiliza esses recibos. Nesses casos, aceite o contador somente com evidência de continuidade da identidade na origem. Se houve reset, troca de tabela, inserção externa ou restauração que possa ter baixado esse limite, reconcilie com backups e evidências históricas antes de autorizar. [Metadados SQL Server](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-identity-columns-transact-sql)

## 4. Validar e publicar manualmente

Use um SHA que contenha o [modo de manutenção](DEPLOYMENT.md#modo-de-manutenção) com `Maintenance__Enabled=true` desde o primeiro startup do candidato. Valor efetivo conflitante impede a inicialização. O middleware só vale para esse binário. No serviço Render atual, a proteção de ingresso precisa cobrir também o endereço público direto durante a retomada e a troca. Se a transição não puder ser verificada, mantenha o serviço anterior suspenso e valide o candidato em serviço separado. Para a validação inicial, mantenha `cdb_api` em leitura e as credenciais de escrita de imagens fora da configuração efetiva do processo. A readiness consulta a existência atual de `Admin` e `User` a cada sonda em manutenção. Teste somente as rotas públicas permitidas, sem iniciar login ou gravação.

1. Compare integralmente as dez tabelas com o snapshot protegido, usando a identidade de auditoria. Compare os campos por chave primária, contagem e diferenças de valores, tratando formatos de data, booleanos e binários de acordo com seus tipos. Inclua hashes e stamps do Identity sem exibir seus valores, recibos, imagens, FKs e órfãos. Compare o histórico de migrations antes e depois e valide os quatro próximos IDs pelo estado das sequências. Tokens de concorrência do SQL Server não são dados de carga. Uma ETag válida do SQL Server recebe `412` no candidato. Recarregue a edição e, se necessário, confirme a atualização outra vez.
2. Revise as ACLs efetivas de `cdb_api`: role sem privilégios administrativos/DDL, apenas operações da aplicação, `USAGE` das sequências necessárias, sem `DELETE` sobre recibos. Confira `anon` e `authenticated` sem acesso efetivo, Data API desativada e revogação das permissões de carga. Faça o teste de identidade e TLS com `cdb_api`, sem iniciar a aplicação.
3. Com manutenção ativa, configure no Render `ConnectionStrings__DefaultConnection` do Supabase com TLS `VerifyFull`, CA, porta 5432 e limite de quatro por pool. Preserve issuer, audience e chave JWT se já aprovados, verifique CORS para as origens reais e preserve as opções de obrigatoriedade de `If-Match` e `Idempotency-Key` conforme o contrato publicado. Nunca copie a senha para logs ou anotações.
4. Se a política do Render exigir a troca de configuração via deploy, coordene a configuração e a publicação sob a barreira. Faça o deploy manual do **SHA PostgreSQL aprovado**, confirme em Events o SHA efetivamente publicado e garanta que o processo anterior não está atendendo ou escrevendo. Publique o frontend somente se necessário para o SHA compatível aprovado.
5. Valide `/health/live` e `/health/ready`, seed, logs com TraceId, destino efetivo, catálogos, filtros, ETag de edição, imagens apenas para leitura, autorização administrativa, recuperação de recibo existente e latência a partir do Render. Antes de reabrir, evite login que possa alterar lockout e qualquer criação. Faça uma verificação de JWT sem expor o token. Se um smoke precisar escrever, trate sua execução como início oficial da janela com escritas no PostgreSQL.
6. Reabra o tráfego após aceite manual. Preserve chaves e payloads das tentativas pendentes. Consulte a rota de recuperação da operação com a chave original. Uma resposta inconclusiva requer reconciliação antes de iniciar outra criação. Acompanhe 5xx, 503, conexão, autenticação e latência aquecida a partir do Render. Registre os resultados, o horário da primeira escrita, inclusive Identity ou callback, e o estado inicial das sequências.

## 5. Retorno e abortamento

Mantenha a proteção de ingresso durante um rollback. Um artefato anterior pode ignorar `Maintenance__Enabled` e reutilizar variáveis do deploy de origem. Reconfirme binário e banco efetivos antes de reabrir. Remova a barreira de escrita somente após reconciliar o estado e receber autorização para liberar o tráfego.

- **Antes de qualquer escrita confirmada no PostgreSQL após a importação:** mantenha a manutenção, encerre e drene o candidato, restaure o SHA SQL Server e a configuração Azure anteriores, confirme o destino e as permissões, remova somente a barreira planejada e valide antes de reabrir. Preserve o destino e todos os artefatos para diagnóstico.
- **Após uma escrita, ou quando o resultado for incerto:** mantenha ambos os lados sem escritas, preserve os recibos e reconcilie as alterações, IDs, Identity, imagens e idempotência antes de qualquer reabertura no Azure. A exportação atual é unidirecional. Operações SQL e assets externos podem ter cronologias diferentes. A equipe deve aprovar um plano específico de reconciliação ou manter o PostgreSQL e corrigir a falha.
- Considere bloqueadores um SHA incorreto, destino ou TLS inesperado, origem ainda gravável, banco divergente, permissões inadequadas, falhas de readiness e ausência de uma rota de retorno confirmada. O rollback usa um registro de decisão com horários, artefatos, o último estado verificado e o responsável pela liberação.
- **GO para reabertura:** aceite manual, origem congelada, manifesto v2 revisado, dez tabelas e quatro sequências reconciliadas, histórico EF preservado, identidades e permissões verificadas, smoke tests de leitura saudáveis e SHA publicado confirmado. Registre autorizações separadas para início da janela, limpeza/carga, alteração da conexão/deploy e reabertura.

## 6. Reproduzir o ensaio de exportação e carga

Use SQL Server e PostgreSQL descartáveis, com as migrations respectivas já aplicadas. Crie a origem local `cut_origin` com isolamento SNAPSHOT e o destino local `postgres` num contêiner nomeado `cdb-cut-<oito hexadecimais>-pg`. Os catálogos devem estar vazios. Injete `CDB_CUTOVER_TEST_SQL` no PowerShell com credencial local de preparação e endpoint `tcp:127.0.0.1,<porta>`.

```powershell
.\scripts\Test-CatalogExport.ps1 -PostgresContainer cdb-cut-1234abcd-pg
```

O ensaio cria uma credencial SQL de leitura no ambiente descartável, gera o manifesto, semeia um destino fictício e injeta uma falha depois dos quatro reinícios. Compara todas as colunas exportadas como valores tipados nas dez tabelas, valida o histórico EF, testa a recusa de um replay e repete a substituição autorizada. Confere as primeiras inserções com os IDs 1, 13, 131 e 211 e recusa estouro do tipo. Descarte os contêineres e a credencial local ao concluir. Use a mesma matriz de verificações na operação, com a credencial de auditoria apropriada e os artefatos de exportação protegidos.

Em ensaio local com SQL Server 2022 e PostgreSQL 17, a falha após os quatro reinícios devolveu o destino à categoria de ensaio e à sequência anterior, `77` ainda não chamada. A exportação e conferência do manifesto levaram 0,92 s. A carga, comparação tipada e inspeção do histórico levaram 6,96 s. O teste de falha e rollback levou 1,58 s. Essas durações incluem chamadas locais aos contêineres.

Também foi ensaiada a execução do backend SQL Server de `c1ec13d` e do candidato PostgreSQL sob identidades restritas. A drenagem do ingresso levou 0,61 s e a requisição previamente admitida terminou antes do fechamento. O ingresso recusou 11 combinações de rota e método, incluindo upload. As sessões restritas perderam DML efetivo nas dez tabelas, e a API recusou a criação que chegou diretamente durante a barreira. O primeiro retorno restaurou o SQL Server sem escrita no candidato. No segundo, a criação PostgreSQL consumiu o ID 131 e deixou um recibo adicional. O teste descartou a opção de retorno direto ao SQL Server. Uma ETag válida da origem recebeu `412` no candidato. O teste usou um ingresso local e armazenamento externo desabilitado. Revalide o mecanismo de suspensão, o SHA e a latência no Render na janela aprovada.
