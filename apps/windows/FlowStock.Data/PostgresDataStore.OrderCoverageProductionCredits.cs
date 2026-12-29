using FlowStock.Core.Abstractions;
using FlowStock.Core.Models;
using FlowStock.Core.Services;

namespace FlowStock.Data;

public sealed partial class PostgresDataStore : IOrderCoverageProductionCreditStore
{
    public void CompensateProducedOrderCoverageTransfer(
        OrderCoverageTransfer transfer,
        IReadOnlyDictionary<long, long> restoredSourceOrderLineIds,
        DateTime compensatedAt)
    {
        if (_transaction == null)
        {
            throw new InvalidOperationException("Компенсация выпущенной HU требует общей business transaction.");
        }

        // Order and normalized HU locks were acquired by cancellation. Re-read
        // the actual pallet and its dedicated PRD: the original target PRD may
        // legitimately differ after successful filling.
        var pallet = GetProductionPalletByHuForUpdate(transfer.HuCode);
        var doc = pallet == null ? null : GetDoc(pallet.PrdDocId);
        var tolerance = StockQuantityRules.QtyTolerance;
        InvalidOperationException Unsafe(string reason) => new(
            $"Нельзя отменить заказ: adopted HU {transfer.HuCode}: {reason}.");

        if (pallet == null || pallet.Id != transfer.ProductionPalletId
            || pallet.OrderId != transfer.TargetOrderId
            || !string.Equals(pallet.Status, ProductionPalletStatus.Filled, StringComparison.OrdinalIgnoreCase)
            || !pallet.FilledAt.HasValue || !pallet.AreAllComponentsFilled
            || doc == null || doc.OrderId != transfer.TargetOrderId
            || doc.Type != DocType.ProductionReceipt || doc.Status != DocStatus.Closed)
        {
            throw Unsafe("нет подтверждённого полного выпуска в закрытом PRD");
        }

        if (transfer.Lines.Count == 0 || transfer.Lines.Count != pallet.Lines.Count
            || restoredSourceOrderLineIds.Count != transfer.Lines.Count
            || Math.Abs(transfer.Lines.Sum(line => line.TransferredQty) - transfer.TransferredQty) > tolerance)
        {
            throw Unsafe("состав provenance не совпадает с паллетой");
        }

        var matchedComponents = new HashSet<long>();
        var targetDocLines = GetDocLines(doc.Id).ToDictionary(line => line.Id);
        var restoredLines = GetOrderLines(transfer.SourceOrderId).ToDictionary(line => line.Id);
        foreach (var line in transfer.Lines)
        {
            var matches = pallet.Lines.Where(component =>
                (!line.SourceProductionPalletLineId.HasValue || component.Id == line.SourceProductionPalletLineId.Value)
                && component.DocLineId == line.SourceDocLineId
                && component.OrderLineId == line.TargetOrderLineId
                && component.ItemId == line.ItemId
                && Math.Abs(component.PlannedQty - line.TransferredQty) <= tolerance
                && Math.Abs(component.FilledQty - line.TransferredQty) <= tolerance
                && component.FilledAt.HasValue).ToArray();
            if (matches.Length != 1 || !matchedComponents.Add(matches[0].Id)
                || !targetDocLines.TryGetValue(line.SourceDocLineId, out var docLine)
                || docLine.OrderLineId != line.TargetOrderLineId || docLine.ItemId != line.ItemId
                || Math.Abs(docLine.Qty - line.TransferredQty) > tolerance
                || !string.Equals(docLine.ToHu?.Trim(), transfer.HuCode.Trim(), StringComparison.OrdinalIgnoreCase)
                || !restoredSourceOrderLineIds.TryGetValue(line.Id, out var restoredId)
                || !restoredLines.TryGetValue(restoredId, out var restoredLine)
                || restoredLine.ItemId != line.ItemId)
            {
                throw Unsafe("строки, количество или принадлежность HU изменились после переноса");
            }
        }

        // Credit is granted only for exactly the transferred physical stock, never
        // merely from FILLED/print status. Aggregate mixed components per item.
        var byItem = transfer.Lines.GroupBy(line => line.ItemId)
            .ToDictionary(group => group.Key, group => group.Sum(line => line.TransferredQty));
        var facts = GetForHu(transfer.HuCode);
        if (facts == null || facts.Outbound.Any(row => row.IsEffective && row.Qty > tolerance)
            || GetDocsByOrder(transfer.TargetOrderId).Any(row =>
                row.Type == DocType.Outbound && row.Status == DocStatus.Closed)
            || GetShippedTotalsByOrderLine(transfer.TargetOrderId).Values.Any(qty => qty > tolerance))
        {
            throw Unsafe("есть отгрузка или незавершённый OUTBOUND");
        }

        var stockByItem = facts.Stock.Where(row => row.Qty > tolerance)
            .GroupBy(row => row.ItemId).ToDictionary(group => group.Key, group => group.Sum(row => row.Qty));
        if (stockByItem.Count != byItem.Count || byItem.Any(pair =>
                !stockByItem.TryGetValue(pair.Key, out var stockQty)
                || Math.Abs(stockQty - pair.Value) > tolerance
                || Math.Abs(GetLedgerQtyByDocItemHu(doc.Id, pair.Key, pallet.HuCode) - pair.Value) > tolerance))
        {
            throw Unsafe("физический остаток или ledger выпуска не совпадает с transferred qty");
        }
        var decision = HuMutationEligibilityPolicy.Evaluate(
            facts, HuMutationEligibilityService.ReleaseProducedStockContext(facts, transfer.TargetOrderId));
        if (!decision.Allowed)
        {
            throw Unsafe(string.Join("; ", decision.Reasons.Select(reason => reason.Details)));
        }

        WithConnection(connection =>
        {
            using (var mark = CreateCommand(connection, @"
UPDATE order_coverage_transfers
SET compensation_kind = @kind, compensated_at = @at
WHERE id = @transfer_id AND target_order_id = @target_order_id
  AND source_order_id = @source_order_id AND production_pallet_id = @pallet_id
  AND compensation_kind IS NULL AND compensated_at IS NULL;"))
            {
                mark.Parameters.AddWithValue("@kind", OrderCoverageCompensationKind.ReleaseProduced);
                mark.Parameters.AddWithValue("@at", ToDbDate(compensatedAt));
                mark.Parameters.AddWithValue("@transfer_id", transfer.Id);
                mark.Parameters.AddWithValue("@target_order_id", transfer.TargetOrderId);
                mark.Parameters.AddWithValue("@source_order_id", transfer.SourceOrderId);
                mark.Parameters.AddWithValue("@pallet_id", pallet.Id);
                if (mark.ExecuteNonQuery() != 1)
                    throw Unsafe("provenance изменился во время компенсации");
            }

            foreach (var line in transfer.Lines)
            {
                using var insert = CreateCommand(connection, @"
INSERT INTO order_coverage_production_credits(transfer_line_id, source_order_line_id, qty)
SELECT t.id, ol.id, t.transferred_qty
FROM order_coverage_transfer_lines t
JOIN order_lines ol ON ol.id = @restored_id AND ol.order_id = @source_order_id AND ol.item_id = t.item_id
WHERE t.id = @line_id AND t.transfer_id = @transfer_id; ");
                insert.Parameters.AddWithValue("@restored_id", restoredSourceOrderLineIds[line.Id]);
                insert.Parameters.AddWithValue("@source_order_id", transfer.SourceOrderId);
                insert.Parameters.AddWithValue("@line_id", line.Id);
                insert.Parameters.AddWithValue("@transfer_id", transfer.Id);
                if (insert.ExecuteNonQuery() != 1)
                    throw Unsafe("не удалось записать production credit");
            }
            return 0;
        });
    }

    public IReadOnlyDictionary<long, double> GetProducedCoverageCreditsByOrderLine(long orderId)
    {
        return WithConnection(connection =>
        {
            using var command = CreateCommand(connection, @"
SELECT c.source_order_line_id, SUM(c.qty)::double precision
FROM order_coverage_production_credits c
JOIN order_lines ol ON ol.id = c.source_order_line_id
WHERE ol.order_id = @order_id
GROUP BY c.source_order_line_id;");
            command.Parameters.AddWithValue("@order_id", orderId);
            using var reader = command.ExecuteReader();
            var result = new Dictionary<long, double>();
            while (reader.Read()) result.Add(reader.GetInt64(0), reader.GetDouble(1));
            return result;
        });
    }

    public bool HasProducedCoverageCreditForPallet(long palletId)
    {
        return WithConnection(connection =>
        {
            using var command = CreateCommand(connection, @"
SELECT EXISTS (SELECT 1 FROM order_coverage_transfers t
WHERE t.production_pallet_id = @pallet_id AND t.compensation_kind = @kind);");
            command.Parameters.AddWithValue("@pallet_id", palletId);
            command.Parameters.AddWithValue("@kind", OrderCoverageCompensationKind.ReleaseProduced);
            return (bool)command.ExecuteScalar()!;
        });
    }
}
