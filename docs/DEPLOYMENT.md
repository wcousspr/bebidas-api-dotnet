# Publicação e rollback do Código dos Bares

Consulte também [operação e diagnóstico](OPERATIONS.md) e [backup e recuperação](DISASTER-RECOVERY.md).

## Desenvolvimento e validação

1. Crie uma branch a partir da base adequada e abra um PR com destino a `main`. Revise o diff, a compatibilidade do schema e o comportamento do frontend antes de aprovar.
2. No [workflow](../.github/workflows/ci.yml), confirme que o SHA do PR passou pela restauração e auditoria NuGet, pela consulta de dependências vulneráveis diretas e transitivas, pelo build Release e pelos testes. O workflow roda em PRs para `main`, pushes em `main` e execução manual. Revise os resultados da auditoria. A execução do comando de consulta, por si só, não demonstra ausência de vulnerabilidades.
3. Registre os resultados dos testes adicionais que exigem SQL Server descartável. Os comandos básicos a partir da raiz são:

```powershell
dotnet restore crudEbancoDist8.slnx
dotnet build crudEbancoDist8.slnx --configuration Release --no-restore
dotnet test crudEbancoDist8.slnx --configuration Release --no-build --no-restore
```

A validação local completa registrou **89 testes aprovados**. Na CI atual, **83** são executáveis e **6** dependem de SQL Server e são ignorados quando `CDB_ADMIN_TEST_SQL` não está configurado. Os seis casos foram validados separadamente em SQL Server Developer descartável, incluindo concorrência e rollback transacional. Automatizar esse fixture na CI é uma melhoria futura. Consulte o [README](../README.md#provisionamento-do-primeiro-administrador) para a configuração de teste isolada.

## Render

O deploy automático é acionado por alterações na branch vinculada quando o recurso está habilitado no Render. Antes de publicar, confira a branch e o modo efetivo no painel. Se estiver disponível e configurado, **After CI Checks Pass** permite condicionar o deploy à CI. A configuração efetivamente aplicada não foi verificada nesta etapa. O frontend tem deploy separado.

- Confirme o runtime Docker, o caminho do [Dockerfile](../Dockerfile), o modo `Production` e a porta interna efetiva. O Dockerfile configura `8080`.
- Revise as [variáveis da API](OPERATIONS.md#arquitetura-e-configuracao) no painel e use o mecanismo de segredos. Confirme a origem do frontend, CORS e URLs de compartilhamento.
- Registre o SHA e o deploy anterior saudável. Confira se o artefato ainda aceita rollback.
- Use `/health/live` como **Health Check Path recomendado** e valide readiness manualmente. Confirme o caminho efetivo no painel. A mudança do caminho não foi comprovada. Um caminho novo deve existir na versão que será sondada.
- Após publicação, confira em **Deploys** se o SHA marcado como ativo coincide com o candidato aprovado. Faça essa conferência separadamente para o frontend quando ele também mudar.

[Deploy automático no Render](https://render.com/docs/deploys) · [Health checks no Render](https://render.com/docs/health-checks)

<a id="validacao-apos-publicacao"></a>
## Validação após publicação

1. Pelo domínio público, confirme `200 ok` em `GET /health/live` e `GET /health/ready`, sem redirecionamento nem cache. Readiness confirma o seed e o acesso SQL. Se retornar `503`, confira [operação e diagnóstico](OPERATIONS.md#logs-e-diagnostico) antes de aprovar a publicação.
2. Abra o frontend e valide carregamento de catálogo, categorias, filtros, imagens e links de compartilhamento. Confira erros de rede e CORS.
3. Com conta de teste autorizada, valide login e uma operação administrativa de leitura, como listar usuários. Confirme que uma conta sem privilégio recebe `403` na rota administrativa. Evite gravações em smoke tests de produção.
4. Verifique logs JSON, status e duração. Em uma validação que produza `ProblemDetails`, confira a correspondência do `traceId` com o log. Registre SHA, horário UTC e resultado.

## Migrations, falhas e rollback

O startup e o Dockerfile não aplicam migrations. Para mudanças futuras de schema, revise o script, use um banco isolado para validar, confirme ponto de restauração e obtenha autorização antes da execução. Prefira mudanças aditivas enquanto versões antiga e nova puderem coexistir. Verifique a compatibilidade com ambas antes de promover o candidato. Readiness usa uma consulta de conectividade e não substitui essa validação.

Se o deploy falhar antes de ser promovido, confirme no painel qual versão continua ativa e investigue build, configuração, porta, startup, seed e conectividade. Com liveness no Render, o processo pode ser promovido mesmo com SQL indisponível. Use o smoke test de readiness para detectar essa condição.

Se a versão nova já estiver ativa e causar regressão, selecione o deploy saudável em **Deploys → Rollback**, desde que o artefato esteja disponível e a versão anterior seja compatível com o schema atual. Confira a porta, o caminho de saúde e as configurações reutilizadas, em particular o destino SQL. O rollback pelo painel desabilita autodeploy. Reabilite-o quando a causa for corrigida e a branch estiver segura para publicação. Repita os smoke tests. Rollback de aplicação não reverte banco ou mídia. Se dados precisarem de recuperação, siga o [runbook de recuperação](DISASTER-RECOVERY.md). Este procedimento não registra execução de rollback em produção. [Rollback no Render](https://render.com/docs/rollbacks)

## Console de provisionamento

O projeto `AdminProvisioning` compila separado da API e está ausente na imagem Docker final. A publicação não requer a execução do Console, a criação de um administrador nem variáveis do Console no Render. O startup cria ou confirma as roles, sem promover usuários.

Quando houver autorização para executar o Console, confirme ambiente e destino efetivo, obtenha credenciais SQL temporárias e comece com dry-run. Uma escrita exige confirmação interativa. A ferramenta repete as verificações, serializa execuções concorrentes por bloqueio transacional no banco e verifica a atribuição. Se a operação terminar com resultado de commit incerto, faça novo dry-run no mesmo destino e com o mesmo alvo. `AlreadyAdmin` indica que a atribuição está presente. `DryRunAllowed` indica que, no momento da consulta, a conta ainda pode ser provisionada. Se houver outro administrador, use o fluxo protegido da API. Se estiver inacessível, recupere a conta por procedimento aprovado. O Console não oferece opção de contornar esse bloqueio. [Configuração, comandos e códigos de saída](../README.md#provisionamento-do-primeiro-administrador)
