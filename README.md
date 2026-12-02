# Bebidas API

API REST para gerenciamento de bebidas e categorias, desenvolvida com **ASP.NET Core 10 LTS**, **Entity Framework Core** e **SQL Server**. O projeto inclui autenticação JWT, autorização por roles, testes automatizados e execução com Docker Compose.

## Documentação operacional

- [Operação e diagnóstico](docs/OPERATIONS.md)
- [Backup e recuperação](docs/DISASTER-RECOVERY.md)
- [Publicação e rollback](docs/DEPLOYMENT.md)

## Tecnologias

- C# e .NET 10 LTS / ASP.NET Core Web API
- Entity Framework Core e SQL Server 2022
- ASP.NET Core Identity e JWT Bearer
- AutoMapper
- Swagger / OpenAPI
- Docker e Docker Compose
- xUnit, Moq e testes de integração
- GitHub Actions (CI)

## Funcionalidades

- CRUD de bebidas e categorias
- Cadastro de bebidas em lote
- DTOs e validações
- Filtros por nome, categoria, preço e quantidade
- Ordenação e paginação
- Camada de services, interfaces e injeção de dependência
- Mapeamento com AutoMapper
- Tratamento global de exceções e logging
- Cadastro e login de usuários com JWT
- Autorização por roles **Admin** e **User**
- Gerenciamento de usuários e permissões administrativas

## Estrutura do projeto

- `crudEbancoDist8/`: aplicação ASP.NET Core Web API
- `crudEbancoDist8.Tests/`: testes unitários
- `crudEbancoDist8.IntegrationTests/`: testes de integração
- `Dockerfile`: imagem da API
- `compose.yaml`: serviços da API e do SQL Server

## Pré-requisitos

- .NET SDK 10.0.404, conforme `global.json`, para build, testes e uso do EF fora do Docker
- Docker Desktop com Docker Compose

Na raiz, confirme o SDK selecionado e compile a solução. O `global.json` aceita patches estáveis na faixa 10.0.4xx.

```powershell
dotnet --version
dotnet restore crudEbancoDist8.slnx
dotnet build crudEbancoDist8.slnx --configuration Release --no-restore
```

O manifesto local fixa a ferramenta EF Core. Restaure-a dentro do projeto da API para usar a versão do repositório:

```powershell
Push-Location .\crudEbancoDist8
dotnet tool restore
dotnet tool run dotnet-ef --version
Pop-Location
```

## Executando com Docker Compose (desenvolvimento local)

### 1. Configure as variáveis

Na raiz do repositório, crie um arquivo `.env` (não o envie ao Git):

```dotenv
SQL_SA_PASSWORD=SUBSTITUA_POR_SENHA_FORTE
JWT_KEY=SUBSTITUA_POR_CHAVE_ALEATORIA_LONGA
JWT_ISSUER=BebidasApi
JWT_AUDIENCE=BebidasApiUsers
```

Use valores reais e seguros. `JWT_ISSUER` e `JWT_AUDIENCE` devem corresponder às configurações usadas para emitir e validar tokens. O `.env` é destinado apenas ao desenvolvimento local; não é um mecanismo de gerenciamento de segredos para produção.

### 2. Inicie somente o SQL Server

```powershell
docker compose up -d sqlserver
docker compose ps
```

Aguarde o SQL Server estar saudável antes de continuar.

### 3. Aplique as migrations no banco Docker

No **PowerShell do Windows**, na raiz do repositório, carregue a senha do `.env` e defina a connection string **apenas para esta sessão**:

```powershell
$env:SQL_SA_PASSWORD = (Get-Content .env | Where-Object { $_ -match '^SQL_SA_PASSWORD=' } | Select-Object -First 1) -replace '^SQL_SA_PASSWORD=', ''
$env:ConnectionStrings__DefaultConnection = "Server=tcp:127.0.0.1,1433;Database=DistribuidoraDb;User Id=sa;Password=$env:SQL_SA_PASSWORD;Encrypt=True;TrustServerCertificate=True"

Push-Location .\crudEbancoDist8
dotnet tool run dotnet-ef database update
Pop-Location
```

> Esse comando é voltado ao ambiente local Windows, com a porta 1433 do banco Docker publicada em `127.0.0.1`. Não use a connection string do LocalDB ao aplicar migrations no Docker.

### 4. Inicie a API

```powershell
docker compose up -d --build
docker compose ps
```

Com os serviços em execução, abra o Swagger em **http://localhost:8080/swagger**.

Para verificar logs:

```powershell
docker compose logs --tail=50 api
```

> O banco Docker é independente do LocalDB. O seed inicializa as roles `Admin` e `User`. Para promover um usuário em um banco local que já possui um administrador, autentique-se com essa conta e use `POST /api/account/users/{userId}/roles/admin`. Para um banco sem administrador, siga o procedimento de provisionamento abaixo.

## Provisionamento do primeiro administrador

O projeto Console `AdminProvisioning` atribui a role `Admin` a uma conta existente em um banco sem administradores. Ele roda separadamente da API, sem endpoint, migrations ou criação automática de usuário. A role `Admin` precisa existir. Cadastre antes a conta pelo fluxo normal e obtenha o ID exato do usuário por um canal autorizado. O provisionamento exige uma conta apta a entrar segundo o Identity, com senha cadastrada e sem bloqueio. As exigências de confirmação são as mesmas configuradas pela API.

Injete a conexão em `CDB_ADMIN_SQL_CONNECTION` por um cofre ou mecanismo equivalente que a forneça apenas ao processo. Não cole valores reais em histórico de shell, comandos, arquivos do repositório ou logs. Configure também `CDB_ADMIN_ENVIRONMENT` com o nome do ambiente e, opcionalmente, `CDB_ADMIN_OPERATOR` com um identificador interno sem dados pessoais. Esse identificador é declaratório e não autentica o operador.

No ambiente local, use conexão TCP em `127.0.0.1` com porta explícita e catálogo igual ao argumento `--database`. Obtenha o nome efetivo do servidor e do banco consultando `SERVERPROPERTY('ServerName')` e `DB_NAME()` numa sessão autorizada. Exemplo com nomes fictícios:

```powershell
$env:CDB_ADMIN_ENVIRONMENT = 'Development'
dotnet run --project AdminProvisioning -c Release -- --environment Development --server sql-local --database bares-local --user usuario-ficticio --dry-run
dotnet run --project AdminProvisioning -c Release -- --environment Development --server sql-local --database bares-local --user usuario-ficticio
```

O dry-run só lê o banco e não reserva a oportunidade de promoção. Na execução de escrita, digite no terminal exatamente a frase mostrada, que inclui ambiente, servidor, banco e ID alvo. A entrada redirecionada é recusada. A ferramenta repete as verificações em uma transação SQL com bloqueio exclusivo para serializar execuções do Console. O alvo já administrador retorna sucesso idempotente. Se existir outro administrador, use o endpoint protegido de promoção com uma conta administrativa existente. Após a atribuição, faça novo login para obter um JWT com a role.

### Execução excepcional autorizada em produção

1. Obtenha autorização registrada. Confirme com outro operador a instância Azure SQL, o banco e o ID exato da conta cadastrada. Se existir um administrador acessível, use o fluxo administrativo normal.
2. Em estação autorizada, injete uma credencial temporária com os privilégios mínimos para ler o Identity e atribuir a role. Use o nome Azure SQL esperado, TLS com validação de certificado e o catálogo explícito. Configure `CDB_ADMIN_ENVIRONMENT=Production`.
3. Rode primeiro a simulação. Somente após verificar o resultado e receber autorização para escrever, repita a execução retirando apenas `--dry-run` e confirme a frase no terminal.

```powershell
dotnet run --project AdminProvisioning -c Release -- --environment Production --server azure-sql-ficticio --database bares-ficticio --user usuario-ficticio --allow-production --dry-run
```

4. Guarde o resultado JSON no registro de mudança, confirme a role com novo dry-run e verifique o login. Remova as variáveis do processo e revogue a credencial temporária. Se houver falha de conexão durante o commit, confira o estado com dry-run antes de tentar novamente.

O bloqueio protege execuções concorrentes da ferramenta no mesmo banco. Coordene qualquer alteração administrativa paralela por outros meios. Se já existir um administrador sem acesso, o Console mantém o bloqueio. Recupere a conta existente por procedimento aprovado. Não há opção de forçar a criação de outro administrador.

| Código | Resultado |
| --- | --- |
| `0` | Provisionado, já administrador ou dry-run permitido. Consulte `result` no JSON. |
| `2` | Argumentos, ambiente ou destino inválidos. |
| `3` | Usuário ou role ausente, conta inelegível ou outro administrador existente. |
| `4` | Confirmação ausente ou recusada. |
| `5` | Falha operacional, bloqueio indisponível ou rejeição/verificação do Identity. |
| `130` | Operação cancelada antes do commit. |

Os testes SQL do Console precisam de um SQL Server Developer descartável no loopback, com `CDB_ADMIN_TEST_SQL` apontando para o catálogo `master`. Eles criam bancos de teste exclusivos e o descarte do container remove esses bancos. Sem essa configuração, somente os casos que exigem SQL são ignorados. Nunca aponte essa variável para uma instalação compartilhada.

## Executando sem Docker

Configure a connection string e as opções JWT por User Secrets (ou outro provedor seguro de configuração):

```powershell
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "SUA_CONNECTION_STRING" --project .\crudEbancoDist8
dotnet user-secrets set "Jwt:Key" "SUA_CHAVE_JWT" --project .\crudEbancoDist8
dotnet user-secrets set "Jwt:Issuer" "SEU_ISSUER" --project .\crudEbancoDist8
dotnet user-secrets set "Jwt:Audience" "SUA_AUDIENCE" --project .\crudEbancoDist8
```

Para inicializar um banco de desenvolvimento vazio, aplique as migrations existentes e execute a API:

```powershell
Push-Location .\crudEbancoDist8
dotnet tool run dotnet-ef database update
Pop-Location
dotnet run --project .\crudEbancoDist8
```

## Autenticação e autorização

A API usa **ASP.NET Core Identity** para usuários e roles, e **JWT Bearer** para autenticação das requisições. Após fazer login, envie o token no cabeçalho `Authorization: Bearer <token>` ou utilize o botão **Authorize** do Swagger.

Endpoints protegidos podem exigir a role **Admin**. Uma conta recém-cadastrada não deve receber privilégios administrativos automaticamente.

## Testes e integração contínua

O [contrato administrativo de concorrência](docs/DEPLOYMENT.md#concorrencia-nas-edicoes) descreve os endpoints de edição, `ETag`, `If-Match` e a ativação gradual das precondições.

O [contrato de idempotência](docs/DEPLOYMENT.md#idempotência-nas-criações-do-catálogo) descreve o envio de `Idempotency-Key` nas criações de bebidas, categorias e lotes, como recuperar respostas e como ativar a exigência da chave.

Se o resultado for incerto ou a API responder `idempotency-in-progress`, aguarde e preserve a chave e o conteúdo originais. Confirme que o backend compatível está disponível e consulte a rota separada de recuperação da operação. Desative o reenvio automático do POST de criação. Se o resultado continuar inconclusivo, reconcilie manualmente antes de iniciar outra criação.

Após 48 horas, consulte a [rota de recuperação](docs/DEPLOYMENT.md#recuperação-de-criações) da operação com a chave e o conteúdo originais. O snapshot expira, mas a chave de uma criação confirmada permanece consumida.

A substituição de imagem preserva a versão anterior, inclusive quando registros legados compartilham a URL sem registrar o identificador do asset. A API ainda tenta compensar uploads comprovadamente perdedores. O armazenamento pode crescer até a Etapa 125, que tratará da reconciliação de mídia e da coleta de órfãos.

Os fixtures SQLite exercitam o comportamento da aplicação e ignoram `RowVersion` em um contexto exclusivo de testes. SQLite não gera o `rowversion` nativo do SQL Server. Para validar as migrations e os conflitos reais das entidades de catálogo, execute também os testes de persistência em SQL Server Developer descartável no loopback. Eles usam `CDB_ADMIN_TEST_SQL` com catálogo inicial `master`, a mesma configuração dos testes do Console. Os bancos criados pelos testes são descartados junto com o container.

A Etapa 123.5.4 aprovou **164 testes de backend** com a configuração completa e **52 testes de frontend**, totalizando **216 testes permanentes**. O CI atual não provisiona o fixture `CDB_ADMIN_TEST_SQL` exigido por 52 casos de backend. Um check verde não substitui a execução completa das suítes. A automação completa fica para a Etapa 126.

Após restore e build Release, execute os testes unitários e de integração a partir da raiz:

```powershell
dotnet test crudEbancoDist8.slnx --configuration Release --no-build --no-restore
dotnet package list --project crudEbancoDist8.slnx --include-transitive --no-restore
dotnet package list --project crudEbancoDist8.slnx --include-transitive --vulnerable --no-restore
```

O GitHub Actions usa o SDK definido em `global.json`, audita dependências diretas e transitivas e executa o build e os testes. Falhas de acesso ao feed ou aos dados de advisories invalidam a verificação.

## Validação da migração para .NET 10

Use configuração de teste e um SQL Server isolado. Após o build Release, verifique o modelo contra o snapshot e gere o SQL para inspeção:

```powershell
Push-Location .\crudEbancoDist8
dotnet tool run dotnet-ef migrations has-pending-model-changes --context AppDbContext --configuration Release --no-build
dotnet tool run dotnet-ef migrations script --idempotent --context AppDbContext --configuration Release --no-build
Pop-Location
```

A geração do script serve para revisão. Se houver divergência no modelo, identifique a alteração antes de criar uma migration. Em banco isolado, valide a cadeia existente, a precisão do preço, as chaves estrangeiras, o schema do Identity, o cadastro em lote e os resultados de filtros e paginação. Exercite as versões antiga e nova sobre o mesmo schema para confirmar a reversibilidade.

Depois de iniciar a API com o Compose, confirme a configuração do container e a leitura pública:

```powershell
docker compose exec -T api dotnet --list-runtimes
docker compose exec -T api id
docker compose port api 8080
docker compose logs --tail=50 api
curl.exe --fail --silent --show-error http://localhost:8080/api/bebidas
```

Em staging, compare os contratos HTTP com a versão anterior, incluindo tokens emitidos nos dois runtimes sob a mesma configuração de teste, autenticação, CRUD, CORS, uploads e Open Graph. Registre o artefato da versão anterior e as configurações de publicação. Se a nova versão falhar e o schema estiver preservado, restaure a imagem anterior e repita as verificações de saúde e leitura. Uma mudança de schema exige um plano próprio de compatibilidade entre versões.

## Segurança e observações

- Nunca publique `.env`, senhas do SQL Server, chaves JWT ou arquivos de User Secrets.
- Não utilize credenciais de desenvolvimento em produção.
- O SQL Server é publicado apenas na interface local (`127.0.0.1:1433`) na configuração de desenvolvimento.
- O Swagger está habilitado no ambiente `Development`; revise a configuração antes de fazer deploy.
- O banco utiliza volume persistente do Docker. **`docker compose down -v` remove o volume e pode apagar os dados.**
- As migrations não são executadas automaticamente pelo Compose descrito aqui; aplique-as antes da primeira inicialização da API em um banco vazio.

## Status

Projeto backend em evolução, com ambiente Docker local, autenticação, autorização, testes e CI. Próximas etapas: revisão de segurança para produção, deploy e frontend integrado.
