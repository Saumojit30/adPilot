using System.Data.Common;
using AdPilot.Application.Tenancy;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AdPilot.Infrastructure.Persistence;

/// <summary>
/// Sets SESSION_CONTEXT (OrganizationId + UserId, read-only, explicit
/// NULL when absent) on every SQL Server connection the app DbContext
/// opens, so T1's RLS predicates become a live second barrier on
/// normal EF paths (T3 design §5, ADR-002).
///
/// Ordering rule: the ambient tenant scope must be established BEFORE
/// the DbContext first opens its connection. Beginning a scope after
/// a connection is open does not change that connection's context
/// (read-only) — switching tenant requires a new DI scope/DbContext.
///
/// SQLite substitute connections are ignored: session context does
/// not exist there, and local tests prove nothing about it.
/// </summary>
public sealed class SessionContextConnectionInterceptor(ITenantContext tenant)
    : DbConnectionInterceptor
{
    public override void ConnectionOpened(
        DbConnection connection, ConnectionEndEventData eventData)
    {
        if (connection is SqlConnection sqlConnection)
        {
            SessionContextSetter.Set(
                sqlConnection, tenant.OrganizationId, tenant.UserId);
        }
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (connection is SqlConnection sqlConnection)
        {
            await SessionContextSetter.SetAsync(
                sqlConnection, tenant.OrganizationId, tenant.UserId,
                cancellationToken);
        }
    }
}
