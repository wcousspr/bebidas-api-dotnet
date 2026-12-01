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

<a id="concorrencia-nas-edicoes"></a>
## Concorrência nas edições

Aplique a migration `20261130012932_AddOptimisticConcurrencyRowVersions` de forma autorizada antes de subir o novo binário. Os detalhes administrativos são `GET /api/bebidas/{id}/edicao` e `GET /api/categorias/{id}/edicao`. Eles mantêm as regras de autorização administrativa e devolvem JSON sem cache. A bebida inclui `categoryId` e a URL atual da imagem, sem campos derivados da categoria. Os detalhes e as listas públicas existentes mantêm seus contratos.

Guarde a `ETag` forte da mesma resposta que preencheu o formulário e envie o valor completo, incluindo aspas, em `If-Match` no `PUT` ou `DELETE` de uma bebida ou categoria e no `POST` de imagem. A tag é opaca. Na implementação, combina versão de formato, `RowVersion` em Base64 e o hash SHA-256 dos bytes do JSON de edição. O endpoint entrega uma representação UTF-8 fixa. Se forem introduzidas variantes de representação ou codificação, cada variante precisa de um validador forte apropriado. O CORS expõe `ETag` às origens já autorizadas.

Exemplo com host e credencial fictícios. Substitua `$ETAG_CAPTURADA` pelo header completo do primeiro retorno.

```sh
curl -i -H "Authorization: Bearer <token>" https://api.example.test/api/categorias/7/edicao
curl -i -X PUT -H "Authorization: Bearer <token>" -H "If-Match: $ETAG_CAPTURADA" \
  -H "Content-Type: application/json" -d '{"name":"Categoria revisada"}' \
  https://api.example.test/api/categorias/7
```

| Status | Significado |
| --- | --- |
| `400` | Header presente e inválido. Envie uma única tag forte de edição, sem curinga, lista ou tag fraca. |
| `404` | Registro ausente na consulta inicial após validação do pedido. |
| `409` | Conflito de negócio, como categoria com bebidas vinculadas. |
| `412` | Versão desatualizada ou gravação concorrente após a leitura. Consulte o estado atual e revise o rascunho antes de tentar novamente. |
| `428` | Header ausente quando a precondição é obrigatória. Consulte a edição e envie a tag original. |

Os novos erros usam `ProblemDetails` com `traceId` e tipos estáveis `urn:codigo-dos-bares:problem:invalid-if-match`, `urn:codigo-dos-bares:problem:edit-conflict` e `urn:codigo-dos-bares:problem:if-match-required`. Autenticação e autorização preservam `401` e `403`. Não reenvie automaticamente com uma tag mais recente.

Um `PUT` válido sem alteração efetiva mantém a resposta de sucesso e pode não emitir `UPDATE` nem trocar a versão. Nesse caso, a precondição é verificada no momento da leitura. Uma versão já desatualizada é rejeitada mesmo que os campos enviados coincidam com o estado atual. Os retornos legados de criação e atualização não emitem tag, pois não correspondem à representação de edição. Consulte `GET .../edicao` para obter a próxima versão.

A configuração `Concurrency:RequireIfMatch` usa `false` por padrão e pode ser definida pela variável `Concurrency__RequireIfMatch`. No modo compatível, clientes legados ainda podem escrever sem token e causar *lost update*. Tags presentes são sempre validadas. Aplique a migration, publique o backend em modo compatível e integre e valide o frontend antes de ativar a exigência. Se precisar reverter o frontend, retorne o backend ao modo compatível antes. Preserve a coluna aditiva no rollback de aplicação.

### Upload e substituição de imagens

`POST /api/bebidas/{id}/imagem` mantém `multipart/form-data` com o campo `file`. A tag esperada vem de `GET /api/bebidas/{id}/edicao` da **bebida pai**, incluindo para substituir uma imagem já existente. Após criar uma bebida, use o ID retornado para consultar a edição e capture a tag antes do primeiro upload. O sucesso continua retornando `200` com `mensagem` e `imageUrl`. Consulte novamente a edição para obter a nova tag. Não reutilize a tag anterior.

A API valida a tag antes de chamar o armazenamento. Cada upload usa um PublicId novo gerado no servidor, sem sobrescrever um asset existente. A gravação SQL mantém a versão lida e não mantém transação aberta durante o upload. Em conflito confirmado, ou cancelamento antes de iniciar a gravação, a compensação tenta excluir apenas o novo asset da operação, com espera de até cinco segundos e token independente do pedido. Se a exclusão não for confirmada, a API registra o PublicId e preserva o resultado original da operação. O SDK pode continuar uma exclusão em andamento depois de expirar a espera.

Uma falha de conexão durante a persistência pode acontecer após o commit. A API bloqueia o reenvio automático da escrita pelo EF e consulta a referência usando outro contexto. Se ID e URL persistidos corresponderem ao novo upload, confirma sucesso. Sem confirmação, mantém o asset para revisão e propaga a falha. Não reenvie o upload automaticamente nesse caso. Consulte a edição e use os logs antes de tentar novamente.

A API mantém a imagem anterior após qualquer substituição bem-sucedida. Bebidas legadas podem compartilhar a URL de um asset com `ImagePublicId` nulo. Consultar também a URL deixaria uma janela entre a leitura no SQL e a exclusão no provedor. A retenção pode aumentar temporariamente o uso de armazenamento. A compensação descrita acima continua limitada ao novo asset de uma operação comprovadamente perdedora.

SQL e Cloudinary não compartilham transação. Compensações sem confirmação, coleta de órfãos e reconciliação ampla de mídia ficam para a Etapa 125. O AUD-02 permanece aberto até a integração do frontend, a publicação coordenada e a ativação obrigatória de `If-Match`.

## Console de provisionamento

O projeto `AdminProvisioning` compila separado da API e está ausente na imagem Docker final. A publicação não requer a execução do Console, a criação de um administrador nem variáveis do Console no Render. O startup cria ou confirma as roles, sem promover usuários.

Quando houver autorização para executar o Console, confirme ambiente e destino efetivo, obtenha credenciais SQL temporárias e comece com dry-run. Uma escrita exige confirmação interativa. A ferramenta repete as verificações, serializa execuções concorrentes por bloqueio transacional no banco e verifica a atribuição. Se a operação terminar com resultado de commit incerto, faça novo dry-run no mesmo destino e com o mesmo alvo. `AlreadyAdmin` indica que a atribuição está presente. `DryRunAllowed` indica que, no momento da consulta, a conta ainda pode ser provisionada. Se houver outro administrador, use o fluxo protegido da API. Se estiver inacessível, recupere a conta por procedimento aprovado. O Console não oferece opção de contornar esse bloqueio. [Configuração, comandos e códigos de saída](../README.md#provisionamento-do-primeiro-administrador)
