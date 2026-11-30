using System.Data.Common;
using Advocacia.BuildingBlocks.Application.Abstractions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Advocacia.BuildingBlocks.Infrastructure.Persistence.Interceptors;

/// <summary>
/// A cada conexão aberta pelo EF Core, aplica o tenant atual (<see cref="ITenantContext"/>)
/// como variável de sessão do Postgres (<c>app.current_tenant</c>), que as políticas de
/// RLS leem via <c>current_setting('app.current_tenant')</c> — ver ADR-004. Reaplicar a
/// cada Open() (não só na primeira vez) é necessário porque o Npgsql reutiliza conexões
/// físicas do pool entre logical opens de tenants diferentes.
///
/// A interpolação de <see cref="ITenantContext.TenantId"/> (um <see cref="Guid"/>) direto
/// no SQL é segura aqui: Guid.ToString() nunca produz aspas, ponto-e-vírgula ou qualquer
/// caractere que permita injeção, e o comando SET do Postgres não aceita parâmetros.
///
/// Sem tenant, a variável é LIMPA (<c>RESET</c>) em vez de simplesmente não emitir nada: se a
/// conexão física foi reaproveitada sem reset de sessão (pooler externo em modo transaction,
/// ou <c>No Reset On Close</c>), pular o SET deixaria o contexto sem tenant herdar o do cliente
/// anterior — justamente o caso em que o RLS deveria negar tudo. Medido com PgBouncer em
/// docs/database/performance-consultas.md. Custo: uma ida e volta a mais só nos Opens sem tenant
/// (login, cadastro, jobs entre tenants).
///
/// A população de ITenantContext a partir do JWT (TenantContextMiddleware, em Platform.Api)
/// é implementada na Etapa 0.3 — este interceptor já funciona hoje com qualquer código que
/// chame ITenantContext.SetTenant (testes de integração, seeds, jobs).
/// </summary>
public sealed class TenantContextInterceptor(ITenantContext tenantContext) : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ApplyTenant(connection);
        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await ApplyTenantAsync(connection, cancellationToken);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
    }

    private void ApplyTenant(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = BuildCommandText();
        command.ExecuteNonQuery();
    }

    private async Task ApplyTenantAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = BuildCommandText();
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private string BuildCommandText() => tenantContext.HasTenant
        ? $"SET app.current_tenant = '{tenantContext.TenantId}'"
        : "RESET app.current_tenant";
}
