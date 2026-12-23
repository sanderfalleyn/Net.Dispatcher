using System.Data;
using System.Data.Common;

namespace Net.Dispatcher;

/// <summary>What the tables of the Dispatcher share: commands on the connection of <see cref="DbSession"/>, in its transaction.</summary>
internal static class DapperSql
{
    public static DbCommand CreateCommand(this DbSession session, string sql)
    {
        var command = session.Connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = session.Transaction;
        return command;
    }

    // The type of a value is left to the database driver; a null needs one, which defaults to a string.
    public static void AddParameter(this DbCommand command, string name, object? value, DbType typeOfNull = DbType.String)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (value is null)
        {
            parameter.DbType = typeOfNull;
        }

        command.Parameters.Add(parameter);
    }

    public static DateTime? UtcOrNull(this DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);

    public static string? StringOrNull(this DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
