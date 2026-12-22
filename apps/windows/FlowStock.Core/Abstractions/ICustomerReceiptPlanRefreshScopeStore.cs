namespace FlowStock.Core.Abstractions;

/// <summary>
/// Candidate scope for CUSTOMER receipt-plan validation after cancellation.
/// Include every CUSTOMER with existing plan lines, even terminal orders and
/// lines without HU codes: the canonical refresh may need to remove them.
/// </summary>
public interface ICustomerReceiptPlanRefreshScopeStore
{
    IReadOnlyList<long> GetCustomerOrderIdsWithReceiptPlans();
}
