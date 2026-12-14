# Operação do Código dos Bares

Consulte também [publicação e rollback](DEPLOYMENT.md), [backup e recuperação](DISASTER-RECOVERY.md) e o [README](../README.md).

<a id="arquitetura-e-configuracao"></a>
## Arquitetura e configuração

| Componente | Responsabilidade |
| --- | --- |
| Frontend, Render Static Site | Exibe catálogo, categorias e imagens e consome a API. Tem publicação própria. |
| Backend, Render Web Service | Executa a API ASP.NET Core .NET 10 em Docker. Usa EF Core 10, ASP.NET Core Identity, JWT e autorização por roles. O Dockerfile configura HTTP interno na porta 8080 e executa como usuário não root. |
| PostgreSQL no Supabase | Destino do catálogo, categorias, contas, vínculos de roles, referências de imagens e histórico de migrations. O Azure SQL é a origem até o corte autorizado. |
| Cloudinary | Armazena e entrega imagens. O SQL guarda `ImageUrl` e `ImagePublicId`, sem os arquivos em si. |
| GitHub Actions | Restaura e audita dependências, compila e executa testes. A publicação do serviço é responsabilidade do Render. |

O backend lê as configurações abaixo. Use o gerenciador de segredos do ambiente para valores confidenciais. Confira os nomes e o destino no painel sem copiar valores para tickets ou logs.

| Variável | Uso |
| --- | --- |
| `ConnectionStrings__DefaultConnection` | Conexão com o catálogo SQL correto. |
| `Jwt__Key`, `Jwt__Issuer`, `Jwt__Audience`, `Jwt__ExpiresMinutes` | Assinatura, validação e validade dos tokens. Mantenha emissão e validação coerentes. |
| `Compartilhamento__ApiBaseUrl`, `Compartilhamento__FrontendBaseUrl` | Origens públicas HTTP(S) usadas nos links e metadados de compartilhamento. Confira também se a origem do frontend está permitida pela política CORS da API. |
| `Cloudinary__CloudName`, `Cloudinary__ApiKey`, `Cloudinary__ApiSecret` | Configuração usada nas operações de imagem. |
| `ASPNETCORE_ENVIRONMENT` | O ambiente efetivo da API deve ser `Production` no Render. |
| `Maintenance__Enabled` | `true` permite somente as quatro rotas documentadas de leitura. Padrão `false`. A alteração é lida no próximo startup. |
| `ASPNETCORE_HTTP_PORTS`, `Logging__LogLevel__*` | Ajustes operacionais quando necessários. Confira a porta com o Render e preserve os filtros de logging do projeto. |

O Console administrativo tem configuração separada, descrita no [README](../README.md#provisionamento-do-primeiro-administrador). O repositório da API não define o nome da variável de build usada pelo frontend para apontar para a API. Confira esse valor no projeto do frontend.

## Saúde, inicialização e banco

| Sondagem anônima | O que verifica | Resultado |
| --- | --- | --- |
| `GET /health/live` | O processo atende HTTP, independente de seed, SQL e Cloudinary. | `200 ok`. Se o processo não responder, o cliente verá falha de conexão ou resposta do proxy. |
| `GET /health/ready` | Roles inicializadas e conectividade SQL com `SELECT 1`. | `200 ok` ou `503 unavailable`. |

As respostas são texto simples, sem cache ou detalhes internos. As rotas não redirecionam o HTTP interno para HTTPS. A sondagem PostgreSQL tem orçamento cooperativo de três segundos, incluindo a abertura, e usa uma conexão Npgsql sem retentativas do EF Core. Ela não confirma as migrations aplicadas nem a saúde da entrega de imagens.

O processo abre a porta sem esperar pelo seed. Um worker confirma ou cria as roles `Admin` e `User` com um escopo por tentativa e timeout cooperativo de 10 segundos. As tentativas são sequenciais. Falhas transitórias usam intervalos de 5, 10, 20 e até 30 segundos. O worker considera os códigos SQL na cadeia de exceções e prioriza falhas permanentes conhecidas de credenciais, permissão ou schema. Se parar por erro permanente, corrija a causa antes de reiniciar. Enquanto o seed está pendente, cadastro, login e promoção autorizada podem retornar `503`. A proteção roda após a autorização.

As consultas e gravações normais têm uma estratégia de até cinco retentativas do EF Core, com atraso individual limitado a 10 segundos. Uma queda ou retomada do banco pode causar erros temporários. Antes de repetir uma escrita que falhou, consulte o estado para evitar duplicidade se o resultado anterior for incerto. O seed não executa migrations nem cria administradores.

<a id="logs-e-diagnostico"></a>
## Logs e diagnóstico

Em manutenção, o worker de Identity verifica `Admin` e `User` por leitura no startup. Cada requisição de readiness reavalia as duas roles na mesma consulta e conexão da sonda PostgreSQL, dentro do orçamento existente de três segundos. Uma role ausente retorna `503`. Após a restauração por um operador, a próxima sonda bem-sucedida retorna `200`. Liveness continua independente do banco. Fora da manutenção, readiness mantém a verificação de inicialização do worker e `SELECT 1`. A compactação de recibos é agendada ao final de criações confirmadas. Os eventos de nível Debug `CatalogCleanupScheduled` e `CatalogCleanupStarted` distinguem agendamento de início. Drene os callbacks que já estavam ativos no processo anterior.

No ambiente `Production`, a API emite JSON no console. Busque por horário UTC, rota parametrizada, método, status, duração e `TraceId`. Falhas inesperadas usam nível Error. Respostas `429` e `503` usam Warning. Sondagens bem-sucedidas não geram evento HTTP. A prontidão com erro identifica a verificação afetada apenas nos logs. O mesmo identificador do evento HTTP aparece no campo `traceId` de `ProblemDetails` quando aplicável. Respostas do proxy ou alguns erros de autenticação podem não ter esse campo.

| Status | O que verificar |
| --- | --- |
| `401` | No login, confirme credenciais e considere bloqueio sem tentar inferir se o e-mail existe. Em rota protegida, verifique se há token Bearer, validade, emissor e audiência. Se a chave foi rotacionada, faça novo login. |
| `403` | A identidade foi autenticada, mas não cumpre a policy. Confirme a role e faça novo login após uma promoção para emitir um token com os claims atuais. |
| `409` | Leia a resposta da operação. Exemplos incluem cadastro em conflito e exclusão de categoria ainda vinculada a bebidas. Resolva a condição antes de repetir. |
| `429` | O login usa uma janela fixa de 30 requisições por minuto por instância, compartilhada e sem fila. Aguarde a janela seguinte e evite rajadas. |
| `500` | Correlacione o `traceId` com os logs do Render. Separe SQL, configuração e operação de imagem. Antes de repetir uma escrita, verifique se houve efeito parcial ou commit. |
| `503` | Compare as duas sondagens. Se liveness estiver saudável, confira readiness, eventos do seed, estado do banco ativo e conexão do pooler. Se ambas falharem, confira a instância, a porta, a inicialização e os eventos do Render. |

O Identity bloqueia a conta após cinco falhas por 15 minutos quando o lockout está habilitado. Não compartilhe tokens, corpos, cabeçalhos de autenticação ou caminhos que contenham identificadores de usuários. Envie o horário UTC, a rota e o `traceId` ao responsável.

**Cloudinary.** Se o catálogo carregar sem imagens, confira uma URL afetada e procure pelo `ImagePublicId` no ambiente correto. Se o upload falhar, confira formato e tamanho, se a conta tem acesso e se cota ou serviço estão indisponíveis. Use os logs correlacionados. O cliente de armazenamento é inicializado no fluxo de imagem. Leituras do catálogo continuam possíveis com configuração ausente, e readiness não verifica Cloudinary. Para imagens ausentes, siga o [procedimento de recuperação](DISASTER-RECOVERY.md#cloudinary).

## Monitoramento, custo e acesso administrativo

Segundo o operador, os monitores UptimeRobot de liveness, readiness e frontend foram configurados e o monitoramento externo está temporariamente pausado durante o desenvolvimento. O **Health Check Path recomendado no Render é `/health/live`**. O valor efetivamente aplicado no painel ainda não foi confirmado. Use readiness para conferência manual e após publicação. Liveness saudável sozinho pode mascarar indisponibilidade do SQL ou falha do seed.

O operador informa que o Azure SQL usa a oferta gratuita com suspensão automática. Sondagens frequentes de readiness ou do catálogo podem manter sessões ativas, impedir a suspensão por inatividade ou despertar o banco e consumir a franquia. O plano gratuito não garante custo zero. Confira consumo e comportamento ao atingir o limite no portal. Reavalie monitoramento contínuo, alertas e orçamento quando a utilização comercial aumentar. [Health checks do Render](https://render.com/docs/health-checks) · [Oferta gratuita do Azure SQL](https://learn.microsoft.com/en-us/azure/azure-sql/database/free-tier-faq?view=azuresql)

Use o [Console de provisionamento](../README.md#provisionamento-do-primeiro-administrador) apenas para o primeiro administrador, com aprovação operacional. Se já houver outro administrador, use o fluxo protegido da API. Se a conta existente estiver inacessível, siga o [procedimento de recuperação](DISASTER-RECOVERY.md#perda-de-acesso-administrativo).
