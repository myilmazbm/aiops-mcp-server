using System.Data;
using Microsoft.Data.SqlClient;

namespace AiOps.Mcp.Inventory;

/// <summary>What both tables of the inventory have in common: one row per server, by its name.</summary>
/// <param name="table">A constant of this code; it becomes part of the statements.</param>
public abstract class SqlServerRows(InventoryDatabase database, string table) : IServerRows
{
    protected InventoryDatabase Database { get; } = database;

    public async Task<IReadOnlyList<string>> ListServersAsync(DateTimeOffset before, CancellationToken cancellationToken)
    {
        await using var connection = await Database.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT ServerName FROM {table} WHERE CollectedAtUtc < @before;";
        AddBefore(command, before);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var servers = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            servers.Add(reader.GetString(0));
        return servers;
    }

    public async Task<bool> DeleteAsync(string server, DateTimeOffset before, Func<CancellationToken, Task> deleteTheRest, CancellationToken cancellationToken)
    {
        await using var connection = await Database.OpenAsync(cancellationToken).ConfigureAwait(false);
        // The lock makes a run that reaches the server right now wait, so it stores everything after this.
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, $"DELETE FROM {table} WHERE ServerName = @server AND CollectedAtUtc < @before;", server);
        command.Transaction = transaction;
        AddBefore(command, before);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            return false;

        await deleteTheRest(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static void AddBefore(SqlCommand command, DateTimeOffset before)
        => command.Parameters.Add(new SqlParameter("@before", SqlDbType.DateTime2) { Value = before.UtcDateTime });

    /// <summary>
    /// Explicitly typed parameters: AddWithValue infers nvarchar(&lt;actual length&gt;) per call, which
    /// makes every distinct size a new entry in SQL Server's plan cache.
    /// </summary>
    private protected static SqlCommand CreateCommand(SqlConnection connection, string sql, string server)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add(new SqlParameter("@server", SqlDbType.NVarChar, 255) { Value = server });
        return command;
    }
}
