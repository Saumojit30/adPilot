using System.Data;
using Microsoft.Data.SqlClient;

namespace AdPilot.Infrastructure.Persistence;

/// <summary>
/// The one place sp_set_session_context SQL exists (T3 design §5),
/// shared by the connection interceptor and T2's bootstrap helper.
/// Both keys are always set, read-only, with explicit NULL when
/// absent — the pooled-connection leak defence: a reused pooled
/// connection can never silently retain a previous tenant because
/// every open overwrites both keys before any query runs, and
/// read-only prevents later code on that connection changing them.
/// </summary>
public static class SessionContextSetter
{
    public static async Task SetAsync(
        SqlConnection connection,
        Guid? organizationId,
        Guid? userId,
        CancellationToken ct)
    {
        await using var command = CreateCommand(connection, organizationId, userId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public static void Set(
        SqlConnection connection, Guid? organizationId, Guid? userId)
    {
        using var command = CreateCommand(connection, organizationId, userId);
        command.ExecuteNonQuery();
    }

    private static SqlCommand CreateCommand(
        SqlConnection connection, Guid? organizationId, Guid? userId)
    {
        var command = new SqlCommand(
            "EXEC sp_set_session_context @key = N'OrganizationId', " +
            "@value = @organizationId, @read_only = 1; " +
            "EXEC sp_set_session_context @key = N'UserId', " +
            "@value = @userId, @read_only = 1;",
            connection);
        command.Parameters.Add(new SqlParameter("@organizationId", SqlDbType.UniqueIdentifier)
        {
            Value = (object?)organizationId ?? DBNull.Value,
        });
        command.Parameters.Add(new SqlParameter("@userId", SqlDbType.UniqueIdentifier)
        {
            Value = (object?)userId ?? DBNull.Value,
        });
        return command;
    }
}
