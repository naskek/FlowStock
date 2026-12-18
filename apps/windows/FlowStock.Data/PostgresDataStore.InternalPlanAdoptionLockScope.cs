using FlowStock.Core.Abstractions;
using FlowStock.Core.Models;

namespace FlowStock.Data;

public sealed partial class PostgresDataStore : IInternalPlanAdoptionLockScopeStore
{
    public IReadOnlyList<long> GetOpenInternalOrderIdsForPlanning()
    {
        // CUSTOMER and the two hard-terminal persisted states can never enter
        // the legacy lock set. Keep all other raw types (including legacy
        // spelling) and statuses, especially persisted SHIPPED. Reuse the
        // canonical SQL effective status calculation; do not infer openness
        // from the persisted status or the item-filtered preview.
        const string scopeSql = @"
SELECT o.id
FROM orders o
WHERE o.order_type IS DISTINCT FROM @customer_type
  AND o.status IS DISTINCT FROM @cancelled_status
  AND o.status IS DISTINCT FROM @merged_status";

        return WithConnection(connection =>
        {
            using var command = CreateCommand(connection, $@"
SELECT read_model.id, read_model.order_type
FROM (
{BuildOrderSelectSql(scopeSql)}
) read_model
WHERE read_model.status IN (@draft_status, @in_progress_status)
ORDER BY read_model.id;");
            AddOrderSelectParameters(command);
            command.Parameters.AddWithValue("@customer_type", OrderStatusMapper.TypeToString(OrderType.Customer));
            command.Parameters.AddWithValue("@cancelled_status", OrderStatusMapper.StatusToString(OrderStatus.Cancelled));
            command.Parameters.AddWithValue("@merged_status", OrderStatusMapper.StatusToString(OrderStatus.Merged));
            command.Parameters.AddWithValue("@draft_status", OrderStatusMapper.StatusToString(OrderStatus.Draft));
            command.Parameters.AddWithValue("@in_progress_status", OrderStatusMapper.StatusToString(OrderStatus.InProgress));

            using var reader = command.ExecuteReader();
            var ids = new List<long>();
            while (reader.Read())
            {
                if (OrderStatusMapper.TypeFromString(reader.IsDBNull(1) ? null : reader.GetString(1)) == OrderType.Internal)
                {
                    ids.Add(reader.GetInt64(0));
                }
            }

            return ids;
        });
    }
}
