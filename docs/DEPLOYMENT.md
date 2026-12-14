# Publicação e rollback do Código dos Bares

Consulte também [operação e diagnóstico](OPERATIONS.md) e [backup e recuperação](DISASTER-RECOVERY.md).

## Desenvolvimento e validação

1. Crie uma branch a partir da base adequada e abra um PR com destino a `main`. Revise o diff, a compatibilidade do schema e o comportamento do frontend antes de aprovar.
2. No [workflow](../.github/workflows/ci.yml), confirme que o SHA do PR passou pela restauração e auditoria NuGet, pela consulta de dependências vulneráveis diretas e transitivas, pelo build Release e pelos testes. O workflow roda em PRs para `main`, pushes em `main` e execução manual. Revise os resultados da auditoria. A execução do comando de consulta, por si só, não demonstra ausência de vulnerabilidades.
3. Registre os resultados dos testes de integração com PostgreSQL descartável. Os comandos básicos a partir da raiz são:

```powershell
dotnet restore crudEbancoDist8.slnx
dotnet build crudEbancoDist8.slnx --configuration Release --no-restore
dotnet test crudEbancoDist8.slnx --configuration Release --no-build --no-restore
```

A CI sobe um PostgreSQL descartável para a suíte de integração. Para o corte entre provedores, siga o [procedimento de migração e rollback](POSTGRESQL-MIGRATION.md).

## Render

O deploy automático é acionado por alterações na branch vinculada quando o recurso está habilitado no Render. Antes de publicar, confira a branch e o modo efetivo no painel. Se estiver disponível e configurado, **After CI Checks Pass** permite condicionar o deploy à CI. A configuração efetivamente aplicada não foi verificada nesta etapa. O frontend tem deploy separado.

- Confirme o runtime Docker, o caminho do [Dockerfile](../Dockerfile), o modo `Production` e a porta interna efetiva. O Dockerfile configura `8080`.
- Revise as [variáveis da API](OPERATIONS.md#arquitetura-e-configuracao) no painel e use o mecanismo de segredos. Confirme a origem do frontend, CORS e URLs de compartilhamento.
- Registre o SHA e o deploy anterior saudável. Confira se o artefato ainda aceita rollback.
- Use `/health/live` como **Health Check Path recomendado** e valide readiness manualmente. Confirme o caminho efetivo no painel. A mudança do caminho não foi comprovada. Um caminho novo deve existir na versão que será sondada.
- Após publicação, confira em **Deploys** se o SHA marcado como ativo coincide com o candidato aprovado. Faça essa conferência separadamente para o frontend quando ele também mudar.

[Deploy automático no Render](https://render.com/docs/deploys) · [Health checks no Render](https://render.com/docs/health-checks)

<a id="validacao-apos-publicacao"></a>
## Modo de manutenção

Configure `Maintenance__Enabled=true` antes de iniciar um binário que contém o middleware. O backend valida a variável de ambiente e o valor efetivo na inicialização. Valores inválidos ou uma discordância entre ambos impedem o startup, inclusive se um argumento tentar sobrescrever a variável. Confira o SHA e o evento estruturado `MaintenanceEnabled` nos logs. Para desativar, alinhe a variável e as demais fontes em `false` e inicie novamente o mesmo SHA sob as proteções da janela.

Enquanto o modo estiver ativo, o acesso direto à API só permite `GET /health/live`, `GET /health/ready`, `GET /api/bebidas`, `GET /api/categorias` e preflight CORS de `GET` para essas rotas a partir de uma origem configurada. Login, registro, CRUD, uploads, recuperação e rotas desconhecidas recebem `503` com ProblemDetails, `traceId` e `Cache-Control: no-store`. O compartilhamento de produto fica fora da lista inicial.

Feche o ingresso do binário anterior, drene requisições, transações e callbacks em andamento e verifique o destino efetivo antes da troca. Para a validação inicial, mantenha o usuário PostgreSQL em leitura, incluindo o bloqueio de atualização de recibos e consumo de sequências, e retire do processo as credenciais de escrita do Cloudinary. Restaure a configuração final sob a barreira após os testes de leitura. Em versões sem este middleware, use uma proteção de ingresso independente ou mantenha o serviço suspenso. [Sequência do corte e rollback](POSTGRESQL-CUTOVER.md#4-validar-e-publicar-manualmente)

O teste de manutenção observa os comandos Npgsql no PostgreSQL descartável, incluindo a sondagem SQL feita sem EF, e verifica as permissões efetivas de tabela, coluna e sequência. Também compara os dados e o estado das sequências e observa os eventos de agendamento e início da compactação, com controles positivos. A evidência cobre as requisições e o ciclo de execução exercitados. A validação de permissões efetivas e a drenagem no ambiente de publicação continuam necessárias.

## Validação após publicação

1. Pelo domínio público, confirme `200 ok` em `GET /health/live` e `GET /health/ready`, sem redirecionamento nem cache. Readiness confirma o seed e o acesso SQL. Se retornar `503`, confira [operação e diagnóstico](OPERATIONS.md#logs-e-diagnostico) antes de aprovar a publicação.
2. Abra o frontend e valide carregamento de catálogo, categorias, filtros, imagens e links de compartilhamento. Confira erros de rede e CORS.
3. Com conta de teste autorizada, valide login e uma operação administrativa de leitura, como listar usuários. Confirme que uma conta sem privilégio recebe `403` na rota administrativa. Evite gravações em smoke tests de produção.
4. Verifique logs JSON, status e duração. Em uma validação que produza `ProblemDetails`, confira a correspondência do `traceId` com o log. Registre SHA, horário UTC e resultado.

## Migrations, falhas e rollback

O startup e o Dockerfile não aplicam migrations. Para mudanças futuras de schema, revise o script, use um banco isolado para validar, confirme ponto de restauração e obtenha autorização antes da execução. Prefira mudanças aditivas enquanto versões antiga e nova puderem coexistir. Verifique a compatibilidade com ambas antes de promover o candidato. Readiness usa uma consulta de conectividade e não substitui essa validação.

Se o deploy falhar antes de ser promovido, confirme no painel qual versão continua ativa e investigue build, configuração, porta, startup, seed e conectividade. Com liveness no Render, o processo pode ser promovido mesmo com SQL indisponível. Use o smoke test de readiness para detectar essa condição.

Se a versão nova já estiver ativa e causar regressão, siga primeiro a seção de manutenção e rollback com criações suspensas. Depois selecione o deploy saudável em **Deploys → Rollback**, desde que o artefato esteja disponível e a versão anterior seja compatível com o schema atual. Confira a porta, o caminho de saúde e as configurações reutilizadas, em particular o destino SQL. O rollback pelo painel desabilita autodeploy. Reabilite-o quando a causa for corrigida e a branch estiver segura para publicação. Repita os smoke tests. Rollback de aplicação não reverte banco ou mídia. Se dados precisarem de recuperação, siga o [runbook de recuperação](DISASTER-RECOVERY.md). Este procedimento não registra execução de rollback em produção. [Rollback no Render](https://render.com/docs/rollbacks)

<a id="concorrencia-nas-edicoes"></a>
## Concorrência nas edições

Aplique a migration inicial do PostgreSQL e valide o catálogo antes de subir o novo binário. Os detalhes administrativos são `GET /api/bebidas/{id}/edicao` e `GET /api/categorias/{id}/edicao`. Eles mantêm as regras de autorização administrativa e devolvem JSON sem cache. A bebida inclui `categoryId` e a URL atual da imagem, sem campos derivados da categoria. Os detalhes e as listas públicas existentes mantêm seus contratos.

Guarde a `ETag` forte da mesma resposta que preencheu o formulário e envie o valor completo, incluindo aspas, em `If-Match` no `PUT` ou `DELETE` de uma bebida ou categoria e no `POST` de imagem. A tag é opaca. Na implementação, combina versão de formato, o token `xmin` em Base64 e o hash SHA-256 dos bytes do JSON de edição. O endpoint entrega uma representação UTF-8 fixa. Se forem introduzidas variantes de representação ou codificação, cada variante precisa de um validador forte apropriado. O CORS expõe `ETag` às origens já autorizadas.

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

## Idempotência nas criações do catálogo

A migration inicial PostgreSQL cria a tabela de idempotência com suporte a tombstones. O importador transfere os registros existentes do SQL Server preservando a chave e a versão do fingerprint. O histórico de migrations do Azure permanece na origem.

| Rota administrativa | Sucesso | Configuração para exigir a chave |
| --- | --- | --- |
| `POST /api/bebidas` | `201`, corpo de bebida e `Location` | `Idempotency__RequireKey` |
| `POST /api/categorias` | `200`, corpo de categoria | `Idempotency__RequireKey` |
| `POST /api/bebidas/lote` | `201`, lista na ordem enviada | `Idempotency__RequireBatchKey` |

Ambas as configurações começam em `false`. Com uma chave presente, a API exige um único UUID no formato D, diferente de `00000000-0000-0000-0000-000000000000`, sem espaços, e aplica a proteção integral. Sem chave, o modo compatível usa o fluxo legado, que pode duplicar uma criação após falha de comunicação, inclusive por replay automático de gravações da estratégia de retry do EF Core. Autenticação e autorização administrativas precedem qualquer replay. `If-Match` continua regido pela configuração de concorrência existente.

Exemplo de chamada autenticada, com chave fictícia:

```http
POST /api/bebidas
Authorization: Bearer <JWT_ADMIN>
Content-Type: application/json
Idempotency-Key: 9d319c88-be68-4744-a558-79dbedb5b215

{"name":"Bebida fictícia","price":9.50,"quantity":1,"categoryId":1}
```

Durante a janela de 48 horas, o POST com a mesma chave e o mesmo conteúdo devolve status, JSON e, quando presente, `Location`, mesmo se o catálogo já tiver mudado. Depois de falha de comunicação, use a rota de recuperação abaixo. Na criação com chave, `Location` é um caminho relativo controlado pela API. Use o ID retornado no JSON para continuar o fluxo de criação seguida de upload. O upload tem contrato próprio e continua exigindo a versão da bebida quando `If-Match` está habilitado. CORS permite enviar `Idempotency-Key` nas origens já autorizadas e continua expondo `ETag`.

Os novos erros têm `traceId` e tipo no formato `urn:codigo-dos-bares:problem:<tipo>`.

| HTTP | Tipo | Ação do cliente |
| --- | --- | --- |
| 400 | `idempotency-key-required` | Em uma nova intenção, envie uma chave válida. Para uma tentativa anterior incerta com chave preservada, consulte a rota de recuperação. |
| 400 | `idempotency-key-invalid` | Corrija o cabeçalho. Se já existe uma tentativa pendente, recupere a chave original. |
| 409 | `idempotency-key-reused` | Preserve a tentativa original e reconcilie seu resultado antes de iniciar outra criação. |
| 409 | `idempotency-in-progress` | Aguarde, preserve a chave e o conteúdo e consulte a rota separada de recuperação quando o backend compatível estiver disponível. |
| 409 | `idempotency-key-expired` | Consulte a rota de recuperação. A chave continua consumida mesmo se o recurso tiver sido excluído. |
| 503 | `idempotency-outcome-unknown` | Preserve a chave e o conteúdo, consulte a rota de recuperação e reconcilie manualmente se continuar inconclusivo. |
| 413 | `idempotency-response-too-large` | A tentativa foi revertida. Reduza o conteúdo ou divida o lote em novas intenções explícitas. |

Publique com as duas exigências desativadas, valide replay e recuperação de timeouts com o frontend e identifique os clientes do lote. Ative cada exigência quando os respectivos clientes estiverem preparados. Em caso de timeout ou resultado incerto, aguarde e preserve a chave e o conteúdo originais. Confirme que o backend compatível está disponível antes de consultar a rota separada de recuperação. Desative o reenvio automático do POST de criação. Se o resultado continuar inconclusivo, reconcilie manualmente antes de iniciar outra criação.

A chave primária composta usa `UserId varchar(450) COLLATE "C"`, `Operation smallint` e `Key uuid`. O bloqueio transacional do PostgreSQL deriva uma chave inteira de 64 bits da identidade, operação e chave original. As operações 1, 2 e 3 identificam bebida, categoria e lote.

O hash v1 é SHA-256 dos DTOs já vinculados e validados pelo chamador. Para bebida, a ordem de escrita é nome, descrição, preço, quantidade e categoria. O preço é decimal canônico em cultura invariável, sem zeros de escala e sem arredondamento adicional. Descrição omitida e `null` são equivalentes após vinculação. String vazia continua distinta. O nome é preservado no cadastro individual de bebida e categoria. No lote, aplica-se o mesmo `Trim()` do serviço atual e preserva-se a ordem dos itens. Categoria usa apenas nome. Propriedades JSON fora do DTO, ordem de propriedades recebidas e espaços entre tokens JSON não afetam o hash. Mudanças semânticas futuras precisam de nova versão e política de compatibilidade durante a retenção.

O contexto transacional não repete gravações automaticamente. O bloqueio tenta adquirir um advisory lock transacional por até dois segundos. Após falha de commit, uma leitura independente tenta reconciliar o resultado no destino configurado. Ausência de registro mantém o resultado incerto.

Snapshots JSON de sucesso são limitados a 128 KiB em UTF-16 na validação da API e o caminho local opcional a 512 caracteres. A validação local mediu 364.702 bytes UTF-16 para 25 itens com campos no limite, caracteres escapados e Unicode. O teto de 25 itens não garante que a resposta caiba, e a compatibilidade dos demais consumidores do lote ainda é desconhecida. O fluxo com chave limita a resposta serializada antes do commit. O fluxo sem chave preserva os limites legados. Se for necessário um máximo explícito de itens, valide os consumidores e mantenha o controle do tamanho serializado.

O snapshot fica disponível por 48 horas em UTC. A expiração vale pelo relógio do servidor mesmo antes da compactação. Com conteúdo divergente, o POST devolve `idempotency-key-reused` mesmo após a expiração. A compactação elimina corpo, status HTTP original e Location numa atualização transacional. Identidade, operação, chave única, fingerprint, confirmação, expiração e referências ficam permanentemente na mesma linha, sem vínculo em cascata com o catálogo. Um ID individual cabe sempre. Para lote, os IDs inteiros ficam na ordem original em até 2.048 bytes de JSON ASCII. Quando a lista completa não cabe, a referência fica nula e a confirmação permanece.

O ASP.NET Core executa a compactação após enviar uma resposta de nova criação confirmada, usando escopo próprio e cancelamento do desligamento do host. A compactação usa índice filtrado de snapshots ativos, até 32 candidatos, orçamento de cinco segundos e intervalo mínimo de 15 minutos por processo. O lock global impede duas compactações simultâneas. O lock por chave sem espera pula operações ativas. Sem tráfego ou com muitas expirações, snapshots podem ficar armazenados depois do prazo, mas ficam indisponíveis para replay. Uma falha pode adiar a compactação sem mudar a resposta de criação.

Na validação histórica do SQL Server, 10.000 tombstones com identidades de 36 caracteres, 90% de criações individuais e 10% de lotes com dez IDs reservaram 241 páginas de dados e 177 da chave primária. O índice filtrado de expiração reservou zero páginas para essa amostra composta só de tombstones. O total medido foi 3,27 MiB, cerca de 342 bytes por linha. Projeções lineares em MiB, excluindo snapshots ativos, log, backups e variações de ocupação das páginas:

| Criações/dia | 1 ano | 5 anos | 10 anos |
| ---: | ---: | ---: | ---: |
| 10 | 1,19 | 5,96 | 11,92 |
| 100 | 11,92 | 59,60 | 119,20 |
| 1.000 | 119,20 | 595,98 | 1.191,95 |

Os números históricos ilustram a ordem de grandeza do armazenamento. Avalie o espaço real no PostgreSQL com `pg_total_relation_size`.

### Recuperação de criações

Envie `POST /api/bebidas/recuperacao`, `POST /api/categorias/recuperacao` ou `POST /api/bebidas/lote/recuperacao` com o JWT autorizado, a chave original no cabeçalho `Idempotency-Key` e o corpo original da criação. A chave é obrigatória nessas rotas mesmo no modo compatível. A operação vem da rota, a identidade vem do JWT e o servidor calcula o fingerprint do DTO da mesma forma que na criação. A recuperação consulta sob o mesmo lock por chave e não cria, reserva ou compacta registros. As respostas de recuperação têm `Cache-Control: no-store` após a validação estrutural.

| HTTP | Significado e ação |
| --- | --- |
| 200, `state: "confirmed"` | Use o resultado histórico em `snapshot`, com `statusCode`, `location` e `body`. |
| 200, `state: "confirmed-expired"` | A criação foi confirmada. `snapshot` é nulo; use as referências, se disponíveis, para consultar o catálogo atual. |
| 400 | Corrija o corpo ou o cabeçalho e preserve a intenção original. |
| 401 / 403 | Autentique novamente como a mesma conta autorizada. |
| 409, `idempotency-in-progress` | Aguarde e consulte novamente com a mesma chave e corpo. |
| 409, `idempotency-key-reused` | O conteúdo diverge. Recupere o corpo original antes de repetir a consulta. |
| 503, `idempotency-outcome-unknown` | Ausência de registro ou leitura inconclusiva. Consulte novamente ou reconcilie manualmente. Não transforme ausência em nova criação. |

Um recibo expirado pode ser `{"state":"confirmed-expired","confirmedAtUtc":"2026-12-01T12:00:00+00:00","expiresAtUtc":"2026-12-03T12:00:00+00:00","resourceIds":[42],"snapshot":null}`. Ambos os estados fornecem as datas UTC e `resourceIds`, que pode ser nulo para um lote sem todas as referências disponíveis. Um recibo histórico continua válido após exclusão do recurso. A recuperação nunca retorna dados de outra identidade ou operação. Depois de falha de comunicação sem prova de rollback, mantenha a intenção como inconclusiva até verificar o resultado. Criações legadas sem chave continuam fora dessa garantia.

### Manutenção e rollback com criações suspensas

1. Antes de trocar o binário, suspenda `POST /api/bebidas`, `POST /api/categorias` e `POST /api/bebidas/lote` em uma barreira que independa da versão em execução. Bloqueie novas escritas e confirme que clientes antigos e abas em cache também recebem a recusa. Se houver acesso direto à origem, a barreira precisa cobrir esse acesso.
2. Drene requisições admitidas anteriormente e callbacks de compactação. Confira as criações em andamento antes de trocar de binário. Preserve tentativas inconclusivas para reconciliação.
3. Uma barreira PostgreSQL possível é revogar `INSERT` em `catalog."Bebidas"` e `catalog."Categorias"` da role restrita dedicada. Verifique privilégios efetivos e heranças. Se a barreira não for comprovada, suspenda as escritas pelo serviço.
4. Preserve a tabela de idempotência, os tombstones e o histórico das migrations. Faça rollback somente do binário. Mantenha criações suspensas enquanto houver versão sem a garantia de tombstone. Um binário anterior pode falhar ao interpretar o schema atual e não deve receber tráfego de criação.
5. Confirme o SHA ativo, valide leituras e verifique que as três escritas continuam bloqueadas. Reabra somente após validar uma versão compatível, o replay e a recuperação. Restaure as permissões originais somente se a barreira SQL tiver sido usada.

O rollback no Render pode reutilizar configurações e variáveis de ambiente do deploy-alvo. Antes da troca, identifique todos os destinos e principais SQL efetivos do candidato e do artefato de rollback. A conexão do artefato anterior pode apontar para outro banco ou usar outra identidade. Comprove o bloqueio das três rotas com as identidades efetivas e em todos os caminhos até a API, incluindo o acesso direto à origem. A barreira deve continuar efetiva durante a troca, independentemente do binário e da versão do frontend. Se a proteção não puder ser comprovada, mantenha as criações indisponíveis em todas as entradas da API. [Configurações associadas ao rollback no Render](https://render.com/docs/rollbacks#whats-rolled-back)

Antes da troca de provedor, a Etapa 123.5.4 registrou um ensaio local com SQL Server descartável e identidade restrita. A barreira bloqueou as três criações no candidato e no binário `a4f8a3f`, inclusive para uma aba aberta antes da troca. O candidato voltou a recuperar uma tentativa pendente com a barreira ainda ativa. Em produção, o operador ainda precisa verificar destinos, principais, permissões efetivas e cobertura de todas as entradas. Drene requisições e callbacks antes da troca e preserve o schema expandido, o ledger, os tombstones, as colunas `RowVersion` e o histórico das migrations.

## Console de provisionamento

O projeto `AdminProvisioning` compila separado da API e está ausente na imagem Docker final. A publicação não requer a execução do Console, a criação de um administrador nem variáveis do Console no Render. O startup cria ou confirma as roles, sem promover usuários.

Quando houver autorização para executar o Console, confirme ambiente e destino efetivo, obtenha credenciais SQL temporárias e comece com dry-run. Uma escrita exige confirmação interativa. A ferramenta repete as verificações, serializa execuções concorrentes por bloqueio transacional no banco e verifica a atribuição. Se a operação terminar com resultado de commit incerto, faça novo dry-run no mesmo destino e com o mesmo alvo. `AlreadyAdmin` indica que a atribuição está presente. `DryRunAllowed` indica que, no momento da consulta, a conta ainda pode ser provisionada. Se houver outro administrador, use o fluxo protegido da API. Se estiver inacessível, recupere a conta por procedimento aprovado. O Console não oferece opção de contornar esse bloqueio. [Configuração, comandos e códigos de saída](../README.md#provisionamento-do-primeiro-administrador)
