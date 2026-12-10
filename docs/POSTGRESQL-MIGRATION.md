# Migração do Azure SQL para PostgreSQL

O backend continua em .NET 10, EF Core 10 e ASP.NET Core Identity. O Supabase hospeda o PostgreSQL. As contas da aplicação continuam em `catalog."AspNetUsers"` e os JWTs continuam sendo emitidos pela API. Trate a migração como mudança de banco com janela de manutenção e dois destinos separados.

## 1. Preparar e conferir o destino

1. Registre o SHA e a configuração do serviço Render atual, o projeto/servidor de origem, o projeto de destino, a janela de manutenção e o responsável pela liberação. Confirme backup e restauração de ambos os destinos antes do corte.
2. No painel do Supabase, copie os parâmetros de **Connect → Session pooler**. Confirme host, porta **5432**, projeto e banco. Obtenha o certificado CA fornecido pelo Supabase. Monte somente o CA no ambiente de execução e configure a conexão por variável de ambiente ou User Secrets.
3. Separe as identidades de DDL/carga e de execução. Reserve a primeira para aplicar migrations e rodar a carga. Use uma role dedicada sem propriedade de tabelas na API e, quando possível, verifique as permissões efetivas antes da publicação. Mantenha `catalog` fora dos schemas expostos pela Data API e sem grants a `anon` e `authenticated`.

Formato para `ConnectionStrings__DefaultConnection`, com valores fictícios:

```text
Host=<HOST_DO_SESSION_POOLER>;Port=5432;Database=<BANCO>;Username=<ROLE>.<PROJECT_REF>;Password=<SEGREDO>;SSL Mode=VerifyFull;Root Certificate=<CAMINHO_CA>;Timeout=5;Maximum Pool Size=10
```

Use a sintaxe de escaping de connection strings do Npgsql para senhas com ponto e vírgula ou aspas. Calibre o limite do pool pelo número de instâncias do Render e pelas conexões permitidas no plano. Confirme a verificação de certificado e hostname com a conexão efetiva.

## 2. Criar e revisar o schema

Use um destino vazio com a API desligada. Gere o script localmente com a configuração `Testing`, JWTs fictícios e conexão de design apontada para loopback. Revise o SQL. O script cria o schema `catalog` e as tabelas de catálogo, Identity e idempotência. A tabela de histórico do EF fica em `public`. O `xmin` é uma coluna de sistema do PostgreSQL e não recebe dados na importação.

```powershell
dotnet build -c Release
dotnet ef migrations has-pending-model-changes --project crudEbancoDist8 --configuration Release --no-build -- --environment Testing
dotnet ef migrations script 0 20261209183435_InitialPostgreSql --idempotent --project crudEbancoDist8 --configuration Release --no-build --output postgres-schema.sql -- --environment Testing
```

Aplique o SQL revisado somente no destino aprovado, usando `psql -X -v ON_ERROR_STOP=1 -f postgres-schema.sql` com os parâmetros `PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER`, `PGSSLMODE=verify-full` e `PGSSLROOTCERT` injetados no processo. Forneça a senha por cofre ou arquivo de senha protegido. Confira separadamente `current_database()`, `session_user` e o identificador do projeto no usuário de login do pooler. O EF não deve aplicar migrations automaticamente no startup.

Depois da carga, conceda à identidade de execução `CONNECT` no banco, `USAGE` no schema, DML estritamente necessário nas tabelas do app e `USAGE` nas sequências de identity. Para `"CatalogIdempotency"`, a aplicação precisa de `SELECT, INSERT, UPDATE`; preserve o histórico ao restringir `DELETE`. O seed de Identity precisa ler e inserir roles. Restrinja acesso ao histórico EF e configure grants futuros por migration. Confira que a role de runtime não herda a propriedade ou privilégios de DDL.

## 3. Ensaio e exportação

1. Faça o primeiro ensaio com uma cópia isolada. No corte, suspenda **todas as escritas**, incluindo cadastro e alterações de conta, logins que atualizem lockout, catálogo, uploads, seed e processos externos. Drene requisições e callbacks. Mantenha o binário PostgreSQL desligado até terminar a carga. Uma amostra consistente durante o ensaio não representa, por si só, os dados finais do corte.
2. Injete `CDB_EXPORT_SQLSERVER` no Windows PowerShell 5.1, com conexão criptografada e credencial temporária **somente SELECT** para as tabelas de origem. Confirme que o banco de origem suporta isolamento SNAPSHOT. A exportação falha se alguma coluna esperada estiver ausente, inclusive a migration de tombstones. Caso a origem esteja em uma versão antiga, identifique a divergência e planeje a conversão numa cópia isolada com aprovação antes de prosseguir.
3. Execute o exportador para um diretório **novo**, fora do Git, em volume criptografado e com ACL restrita. Os CSVs contêm hashes de senha, dados pessoais e tokens armazenados pelo Identity. Proteja também os logs de `psql`, pois uma falha de COPY pode mencionar valores. Não imprima, compartilhe ou envie esses arquivos a CI.

```powershell
.\scripts\Export-SqlServerCatalog.ps1 -SourceDatabase <BANCO_AZURE> -OutputDirectory <DIRETORIO_SEGURO>
Set-Location <DIRETORIO_SEGURO>
psql -X -v ON_ERROR_STOP=1 -v target_db=<BANCO_POSTGRES> -v target_role=<ROLE_EFETIVA_SEM_PROJECT_REF> -f import.sql
```

Para ensaio com SQL Server local descartável, use `-LocalRehearsal` e conexão explícita `tcp:127.0.0.1,<porta>`. Compare o destino com o projeto aprovado antes de rodar `import.sql`. A carga confere banco, role da sessão, migration inicial e tabelas vazias. Executa em uma transação, na ordem das FKs, compara as contagens do snapshot e reinicia as quatro sequências de IDs inteiros com os valores do `manifest.json`. Esses valores consideram o contador do SQL Server, as linhas vivas e referências históricas nos recibos. A tabela `__EFMigrationsHistory` do Azure e os tokens `rowversion` ficam na origem.

Se a conexão cair durante o commit da carga, consulte o destino antes de repetir. Verifique todas as contagens e amostras. Uma segunda importação em tabelas preenchidas é recusada. Se necessário, repita em outro destino vazio aprovado.

## 4. Validar e liberar no Render

- Compare cada tabela com `counts.json` e cheque amostras de IDs, nomes Unicode, valores monetários, relacionamentos, vínculos e referências de imagens. Verifique igualdade dos hashes em estação autorizada sem exibi-los. Valide login com contas de teste, emissão de JWT, acesso de Admin e User, catálogo público, health checks e um cadastro em ambiente de ensaio.
- Recupere um recibo ativo e um tombstone importado com a identidade e fingerprint originais. Confirme `409` no POST expirado, `412` para uma ETag válida emitida no SQL Server e uma tag nova ao recarregar a edição no PostgreSQL. Preserve a configuração JWT se sessões existentes precisarem continuar válidas.
- Confirme política de backup/PITR e ensaie restauração do Supabase. Registre capacidade do pool, latência, timeouts, métricas e limites do plano. Valide TLS com `VerifyFull` de dentro do Render sem incluir a conexão nos logs.
- Publique o backend e altere a conexão de forma coordenada, mantendo a manutenção. Faça smoke tests com a barreira de escrita ativa. Reabra após validar o schema, os dados, o seed, os logs e as permissões efetivas. Registre o instante da primeira escrita PostgreSQL para o procedimento de retorno.

## 5. Rollback

Antes da primeira escrita confirmada no PostgreSQL, mantenha a barreira, drene o candidato, restaure o binário SQL Server anterior e sua configuração do Azure, verifique o SHA e os destinos e então reabra. Preserve os dois bancos e o histórico de idempotência.

Depois de qualquer escrita no PostgreSQL, o Azure pode estar desatualizado. Mantenha a manutenção e reconcilie mudanças, sessões, IDs e recibos gerados desde o corte por procedimento separado aprovado. Reapontar diretamente para o Azure nesse cenário pode perder dados ou duplicar criações. O exportador é unidirecional. Retenha os artefatos pelo prazo aprovado e descarte-os em armazenamento seguro após o aceite.
