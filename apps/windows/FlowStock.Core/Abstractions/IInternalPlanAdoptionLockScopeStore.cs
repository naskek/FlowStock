namespace FlowStock.Core.Abstractions;

/// <summary>
/// Read-side lock enumeration for INTERNAL production plan adoption. Returns
/// exactly the IDs of all effective DRAFT/IN_PROGRESS INTERNAL orders, not
/// merely persisted-open orders or item-matching candidates.
/// </summary>
public interface IInternalPlanAdoptionLockScopeStore
{
    IReadOnlyList<long> GetOpenInternalOrderIdsForPlanning();
}
