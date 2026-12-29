using FlowStock.Data;
using FlowStock.Server.Tests.Support;
using Npgsql;

namespace FlowStock.Server.Tests.Diagnostics;

[Collection(PostgresLocationIntegrationTestCollection.Name)]
public sealed class WpfSchemaReadinessPostgresTests
{
    [Fact]
    public void Initialize_CurrentMigratedSchema_ReadOnlySessionSucceeds()
    {
        var readOnly = BuildConnectionString(RequireTestConnection(), null, readOnly: true);
        using (var connection = new NpgsqlConnection(readOnly))
        {
            connection.Open();
            using var command = new NpgsqlCommand("SHOW transaction_read_only;", connection);
            Assert.Equal("on", command.ExecuteScalar());
        }

        new PostgresDataStore(readOnly).Initialize();
    }

    [Theory]
    [InlineData("missing_table", "Missing table 'items'", true)]
    [InlineData("missing_column", "Missing column 'item_types.enable_marking'", true)]
    [InlineData("missing_column", "Missing column 'item_types.enable_marking'", false)]
    [InlineData("quoted_column", "Missing column 'item_types.enable_marking'", true)]
    [InlineData("notification_table", "Missing table 'business_notifications'", true)]
    [InlineData("notification_revision", "Missing column 'orders.notification_revision'", true)]
    [InlineData("notification_payload", "Missing column 'business_notifications.payload'", true)]
    [InlineData("coverage_credit_table", "Missing table 'order_coverage_production_credits'", true)]
    [InlineData("coverage_credit_qty", "Missing column 'order_coverage_production_credits.qty'", true)]
    [InlineData("missing_constraint", "Missing constraint 'ck_orders_terminal_partial_outbound_false'", true)]
    [InlineData("nonnullable_order_id", "'marking_order.order_id' must be nullable", true)]
    [InlineData("nonnullable_order_id", "'marking_order.order_id' must be nullable", false)]
    [InlineData("missing_migrations", "Database schema is not initialized", true)]
    [InlineData("empty_migrations", "no applied migrations", true)]
    public void Initialize_IncompleteSchema_FailsClosed(string scenario, string expectedMessage, bool readOnly)
    {
        var baseConnectionString = RequireTestConnection();

        // Only the dedicated migrated test database may receive the disposable fixture.
        var builder = new NpgsqlConnectionStringBuilder(baseConnectionString);
        Assert.EndsWith("_test", builder.Database, StringComparison.OrdinalIgnoreCase);

        var schema = "wpf_schema_" + Guid.NewGuid().ToString("N");
        using var admin = new NpgsqlConnection(baseConnectionString);
        admin.Open();
        // Never attempt cleanup of a schema that this test did not create.
        RunSql(admin, $"CREATE SCHEMA \"{schema}\";");
        try
        {
            foreach (var table in RequiredFixtureTables)
            {
                RunSql(admin, $"CREATE TABLE \"{schema}\".\"{table}\" (LIKE public.\"{table}\" INCLUDING CONSTRAINTS);");
            }

            RunSql(admin, $"INSERT INTO \"{schema}\".schema_migrations (version, filename, applied_at) VALUES ('V0001', 'fixture.sql', NOW());");
            switch (scenario)
            {
                case "missing_table":
                    RunSql(admin, $"DROP TABLE \"{schema}\".items;");
                    break;
                case "missing_column":
                    RunSql(admin, $"ALTER TABLE \"{schema}\".item_types DROP COLUMN enable_marking;");
                    break;
                case "quoted_column":
                    RunSql(admin, $"ALTER TABLE \"{schema}\".item_types RENAME COLUMN enable_marking TO \"ENABLE_MARKING\";");
                    break;
                case "notification_table":
                    RunSql(admin, $"DROP TABLE \"{schema}\".business_notifications;");
                    break;
                case "notification_revision":
                    RunSql(admin, $"ALTER TABLE \"{schema}\".orders DROP COLUMN notification_revision;");
                    break;
                case "notification_payload":
                    RunSql(admin, $"ALTER TABLE \"{schema}\".business_notifications DROP COLUMN payload;");
                    break;
                case "coverage_credit_table":
                    RunSql(admin, $"DROP TABLE \"{schema}\".order_coverage_production_credits;");
                    break;
                case "coverage_credit_qty":
                    RunSql(admin, $"ALTER TABLE \"{schema}\".order_coverage_production_credits DROP COLUMN qty;");
                    break;
                case "missing_migrations":
                    RunSql(admin, $"DROP TABLE \"{schema}\".schema_migrations;");
                    break;
                case "missing_constraint":
                    RunSql(admin, $"ALTER TABLE \"{schema}\".orders DROP CONSTRAINT ck_orders_terminal_partial_outbound_false;");
                    break;
                case "nonnullable_order_id":
                    RunSql(admin, $"ALTER TABLE \"{schema}\".marking_order ALTER COLUMN order_id SET NOT NULL;");
                    break;
                case "empty_migrations":
                    RunSql(admin, $"TRUNCATE TABLE \"{schema}\".schema_migrations;");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario));
            }

            var candidateConnection = BuildConnectionString(baseConnectionString, schema, readOnly);
            var error = Assert.Throws<InvalidOperationException>(() => new PostgresDataStore(candidateConnection).Initialize());
            Assert.Contains(expectedMessage, error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("migrate.sh", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            // The schema name is generated by this test and is never shared with application data.
            RunSql(admin, $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;");
        }
    }

    private static string RequireTestConnection()
    {
        var connectionString = Environment.GetEnvironmentVariable("FLOWSTOCK_POSTGRES_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Set FLOWSTOCK_POSTGRES_TEST_CONNECTION for PostgreSQL schema readiness tests.");
        }

        return connectionString;
    }

    private static string BuildConnectionString(string connectionString, string? schema, bool readOnly)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            Options = readOnly ? "-c default_transaction_read_only=on" : "-c default_transaction_read_only=off"
        };
        if (schema != null)
        {
            builder.SearchPath = schema;
        }
        return builder.ConnectionString;
    }

    private static void RunSql(NpgsqlConnection connection, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    private static readonly string[] RequiredFixtureTables =
    [
        "schema_migrations",
        "items", "item_types", "vat_rates", "partner_item_sale_prices",
        "write_off_reasons", "orders", "order_lines", "order_receipt_plan_lines",
        "order_coverage_production_credits",
        "docs", "doc_lines", "production_pallets", "production_pallet_lines",
        "ledger", "tsd_devices", "marking_order", "marking_code", "client_blocks",
        "warehouse_action_bundles", "warehouse_action_lines", "warehouse_tasks",
        "warehouse_task_lines", "warehouse_task_events", "locations", "business_notifications"
    ];
}
