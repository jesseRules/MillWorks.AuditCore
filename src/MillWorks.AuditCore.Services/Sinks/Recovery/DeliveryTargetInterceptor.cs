using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

/// <summary>For split runtime commands only. Verify the executing session inside the
/// command, including already open connections and fresh retry scopes. No metadata grants.</summary>
internal sealed class DeliveryTargetInterceptor : DbCommandInterceptor
{
    private readonly AuditInspectionTarget _target;

    internal DeliveryTargetInterceptor(AuditInspectionTarget target)
    {
        if (new[] { target.Server, target.Catalog, target.Principal }.Any(value =>
                string.IsNullOrWhiteSpace(value) || value.Length > 128 || value != value.Trim()))
            throw new AuditPublicationAuthorizationException();
        _target = target;
    }

    public override DbCommand CommandInitialized(CommandEndEventData eventData, DbCommand result) => Guard(result);

    internal DbCommand Guard(DbCommand result)
    {
        if (result is not SqlCommand command || command.CommandType != CommandType.Text)
            throw new AuditPublicationAuthorizationException();

        // Fixed parameter names are reserved on these internal contexts. Binary comparison
        // includes case and whitespace, independent of the database's default collation.
        Bind("@__audit_server", _target.Server);
        Bind("@__audit_catalog", _target.Catalog);
        Bind("@__audit_user", _target.Principal);
        command.CommandText = """
            IF NOT EXISTS (
                SELECT 1 WHERE
                    CONVERT(varbinary(256), CONVERT(nvarchar(128), SERVERPROPERTY('ServerName'))) = CONVERT(varbinary(256), @__audit_server)
                AND CONVERT(varbinary(256), DB_NAME()) = CONVERT(varbinary(256), @__audit_catalog)
                AND CONVERT(varbinary(256), USER_NAME()) = CONVERT(varbinary(256), @__audit_user))
                THROW 51071, 'Audit delivery target mismatch.', 1;

            """ + command.CommandText;
        return command;

        void Bind(string name, string value)
        {
            if (command.Parameters.Contains(name)) throw new AuditPublicationAuthorizationException();
            command.Parameters.Add(name, SqlDbType.NVarChar, 128).Value = value;
        }
    }
}
