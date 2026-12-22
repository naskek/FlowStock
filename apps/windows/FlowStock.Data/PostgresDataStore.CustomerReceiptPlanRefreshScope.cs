using FlowStock.Core.Abstractions;
using FlowStock.Core.Models;

namespace FlowStock.Data;

public sealed partial class PostgresDataStore : ICustomerReceiptPlanRefreshScopeStore
{
    public IReadOnlyList<long> GetCustomerOrderIdsWithReceiptPlans()
    {
        return WithConnection(connection =>
        {
            using var command = CreateCommand(connection, @"
SELECT DISTINCT p.order_id
FROM order_receipt_plan_lines p
INNER JOIN orders o ON o.id = p.order_id
WHERE o.order_type = @customer_type
ORDER BY p.order_id;
");
            command.Parameters.AddWithValue("@customer_type", OrderStatusMapper.TypeToString(OrderType.Customer));
            using var reader = command.ExecuteReader();
            var ids = new List<long>();
            while (reader.Read())
            {
                ids.Add(reader.GetInt64(0));
            }

            return ids;
        });
    }
}
