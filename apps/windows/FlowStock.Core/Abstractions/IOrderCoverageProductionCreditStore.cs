using FlowStock.Core.Models;

namespace FlowStock.Core.Abstractions;

/// <summary>Business production credit, not a second receipt or physical stock movement.</summary>
public interface IOrderCoverageProductionCreditStore : IHuTransactionLockStore
{
    void CompensateProducedOrderCoverageTransfer(
        OrderCoverageTransfer transfer,
        IReadOnlyDictionary<long, long> restoredSourceOrderLineIds,
        DateTime compensatedAt);

    IReadOnlyDictionary<long, double> GetProducedCoverageCreditsByOrderLine(long orderId);
    bool HasProducedCoverageCreditForPallet(long palletId);
}
