# Backup e recuperação do Código dos Bares

Consulte também [operação e diagnóstico](OPERATIONS.md) e [publicação e rollback](DEPLOYMENT.md).

O ensaio de recuperação descrito abaixo vale para o Azure SQL. Para o corte e o retorno entre provedores, siga o [procedimento PostgreSQL](POSTGRESQL-MIGRATION.md). Confirme a política e ensaie o restore do Supabase antes de liberar escritas no novo banco.

### Continuidade da idempotência após PITR

Uma restauração para um ponto no tempo pode perder registros de idempotência e tombstones gravados depois do ponto restaurado. A garantia de idempotência depende da continuidade do histórico persistido. Uma chave ausente na cópia restaurada deixa o resultado inconclusivo e não comprova que a criação original falhou.

Mantenha suspensas as criações administrativas de bebidas, categorias e lotes em todas as entradas da API durante a reconciliação. Preserve a chave e o conteúdo das tentativas pendentes. Compare, quando disponíveis, o histórico da origem, o catálogo restaurado e as evidências posteriores ao ponto de restauração. Consulte a rota separada de recuperação quando o backend compatível estiver disponível. Reconcilie manualmente as tentativas ainda inconclusivas antes de autorizar a reabertura. A ausência da chave não autoriza reenviar o POST de criação.

## Evidências e metas

O operador confirmou retenção **PITR de sete dias** no Azure SQL. A restauração foi feita para o banco temporário isolado `DistribuidoraDB-Restore-Test` em aproximadamente **15 minutos**. No SSMS foram confirmados cinco bebidas, três categorias, um usuário, roles `Admin` e `User`, um vínculo administrativo e nove migrations. Nenhuma bebida estava sem categoria e as referências de imagens foram preservadas. O banco temporário foi excluído após a validação. Esses números descrevem o ponto restaurado, não o volume atual.

O operador também confirmou a conclusão do backup de assets existentes no Cloudinary, processo `2677db2386d53726a46ff039871250c3`. A restauração individual de imagens ainda não foi testada. A existência de referências na cópia SQL não comprova que cada imagem pode ser entregue ou recuperada.

O **RPO é de até 30 minutos** de perda de dados e o **RTO é de até 4 horas** até a retomada da aplicação. São metas operacionais, sem garantia aferida de ponta a ponta. Os 15 minutos medidos correspondem apenas à restauração do banco. O RTO inclui detecção, decisão, validação, eventual troca de destino e retorno ao serviço. Uma exclusão descoberta tarde pode exigir um ponto mais antigo e recuperação seletiva para preservar escritas posteriores.

## Azure SQL

Os backups gerenciados do Azure SQL permitem restauração para um ponto dentro da janela PITR disponível. No portal, abra o **servidor lógico → Backups → Retention policies** para confirmar a retenção efetiva. No banco, abra **Overview → Restore** para conferir o primeiro ponto disponível e a janela aceita. Redundância de backup, LTR e recuperação regional não foram comprovadas neste ensaio. A exclusão do banco e a exclusão do servidor lógico têm caminhos diferentes. Para banco excluído, procure **Deleted databases** no servidor lógico e confirme que há ponto recuperável. Não conte com o mesmo PITR se o servidor lógico tiver sido excluído. [Retenção de backups](https://learn.microsoft.com/en-us/azure/azure-sql/database/automated-backups-change-settings?view=azuresql) · [Restauração do Azure SQL](https://learn.microsoft.com/en-us/azure/azure-sql/database/recovery-using-backups?view=azuresql)

### Restaurar e validar uma cópia isolada

1. Registre o incidente em UTC, a origem, a última operação íntegra conhecida e o alcance da perda. Confirme o ponto de recuperação com o responsável. Para exclusão ou corrupção, escolha um instante anterior ao evento.
2. Obtenha autorização para criar a cópia e confira custo, região, tier e capacidade disponíveis. No banco de origem, abra **Overview → Restore**, selecione PITR, confira o horário UTC e informe um nome exclusivo para o novo banco. Mantenha a API apontando para a origem durante o ensaio. Registre início, conclusão e destino. Não presuma que o banco restaurado esteja coberto pela oferta gratuita.
3. Restrinja o acesso à cópia. No SSMS, crie uma **nova conexão** com o servidor lógico correto e informe o nome do banco restaurado em **Options → Connection Properties → Connect to database**. Use autenticação aprovada e conexão criptografada. Não use `USE` para alternar bancos no Azure SQL Database. Confirme `DB_NAME()` antes de qualquer consulta posterior.
4. Com permissão somente de leitura, confira contagens, migrations, integridade das relações e uma amostra de dados de negócio. Compare com as evidências esperadas para o ponto restaurado. Use consultas agregadas para contas e roles. Não exporte hashes, e-mails ou tokens.

```sql
SELECT DB_NAME() AS BancoConectado;
SELECT COUNT(*) AS Bebidas FROM dbo.Bebidas;
SELECT COUNT(*) AS Categorias FROM dbo.Categorias;
SELECT COUNT(*) AS Usuarios FROM dbo.AspNetUsers;
SELECT Name AS Role FROM dbo.AspNetRoles WHERE NormalizedName IN (N'ADMIN', N'USER');
SELECT COUNT(*) AS VinculosAdmin
FROM dbo.AspNetUserRoles AS ur
JOIN dbo.AspNetRoles AS r ON r.Id = ur.RoleId
WHERE r.NormalizedName = N'ADMIN';
SELECT COUNT(*) AS Migrations FROM dbo.__EFMigrationsHistory;
SELECT COUNT(*) AS BebidasSemCategoria
FROM dbo.Bebidas AS b
LEFT JOIN dbo.Categorias AS c ON c.Id = b.CategoryId
WHERE c.Id IS NULL;
```

5. Em sessão restrita, confira amostras de `ImageUrl` e `ImagePublicId` e compare com o Cloudinary. Se a cópia servir apenas para um ensaio, confirme o nome do recurso antes de excluir o banco temporário com autorização. Registre o resultado, o ponto efetivamente validado, as divergências, o tempo e o descarte. Se servir para recuperação, mantenha a cópia protegida até a decisão de retorno.

## Resposta por incidente

| Incidente | Procedimento |
| --- | --- |
| Indisponibilidade temporária do SQL | Compare liveness e readiness, consulte o estado do Azure e verifique suspensão por inatividade, limite de franquia, firewall, credencial e eventos do seed. Aguarde a recuperação transitória e confirme prontidão. Se o seed parou em erro permanente, corrija a causa e reinicie conforme autorização. Uma indisponibilidade temporária, por si só, não exige restauração. |
| Exclusão de dados | Identifique registros e horário. Restaure uma cópia anterior à exclusão. Compare com a origem e prepare recuperação seletiva, transacional e revisada, preservando escritas posteriores. |
| Corrupção ampla ou origem irrecuperável | Suspenda escritas e preserve a origem e as evidências. Restaure para outra base, valide schema, dados, mídia e roles e escolha entre correção seletiva e mudança do destino. |
| Perda de imagens | Recupere o asset ou reconcilie sua referência seguindo o procedimento Cloudinary. Revalide a entrega no catálogo. |
| Perda de acesso administrativo | Siga o procedimento abaixo. |

### Perda de acesso administrativo

Se houver um administrador acessível, use o fluxo de promoção protegido da API. Se houver administrador cadastrado, mas inacessível, recupere a conta existente por procedimento autorizado de Identity. O Console bloqueia o provisionamento de outro administrador. Se o banco validado não tiver nenhum administrador, use o [procedimento autorizado de primeiro provisionamento](../README.md#provisionamento-do-primeiro-administrador), com dry-run e confirmação. Não edite tabelas do Identity diretamente.

### Cloudinary

1. No ambiente correto do Console, abra **Product Environment Settings → Backup**. Confira se **Enable automatic backup** está ativo e o histórico de **Back Up Existing Assets**. A evidência do processo concluído não confirma, por si só, que o backup automático continua ativo.
2. Identifique o asset pelo `ImagePublicId` exato e confirme tipo, formato e ambiente. Na Media Library, abra **Version History** para inspecionar as versões recuperáveis. Para um asset removido, procure na visão **Deleted assets**, se disponível, e confirme o identificador antes de restaurar. Faça qualquer restauração com aprovação. Se não houver versão recuperável, consulte os originais ou o suporte.
3. Confira que o identificador corresponde ao produto e que `ImageUrl` entrega a imagem esperada. Quando a imagem for recuperada com outro ID ou URL, atualize a referência pelo fluxo administrativo aprovado. Preserve os originais em armazenamento controlado.

SQL e Cloudinary não compartilham um ponto de restauração. Um PITR pode recuperar URLs de assets que foram excluídos ou substituídos depois daquele instante. Registre divergências e valide a entrega. [Backup e gerenciamento de versões do Cloudinary](https://cloudinary.com/documentation/backups_and_version_management)

### Retorno ao serviço

Autorize a troca de destino só após reconciliar o ponto de restauração, o histórico de migrations, a integridade do catálogo e a situação de usuários, roles e imagens. Preserve a origem enquanto for necessária para análise e reconciliação. Se houver mudança de banco, mantenha escritas suspensas até aplicar a configuração autorizada, confirmar o destino e passar pelos [testes de fumaça](DEPLOYMENT.md#validacao-apos-publicacao). Decida quem autoriza reabrir escritas e registre a hora de retorno. Depois de novas escritas, voltar para a origem exige reconciliar os dados entre destinos. Registre RPO e RTO efetivos e as pendências.
