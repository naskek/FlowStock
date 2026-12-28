using System.Globalization;
using FlowStock.Core.Models;

namespace FlowStock.App;

/// <summary>Presentation only: neither commercial write intent nor sales statistics.</summary>
public readonly record struct OrderCommercialAmount(decimal KnownValue, int MissingPriceLines)
{
    public string Format(CultureInfo culture)
    {
        if (MissingPriceLines > 0 && KnownValue == 0m)
        {
            return "—";
        }

        return KnownValue.ToString("N2", culture) + " руб." + (MissingPriceLines > 0 ? " + ?" : string.Empty);
    }
}

public sealed record OrderCommercialSummary(
    OrderCommercialAmount Total,
    OrderCommercialAmount Shipped,
    OrderCommercialAmount Remaining,
    bool HasAutomaticPreview)
{
    public static decimal? ResolvePrice(OrderLineView line, decimal? automaticPreview) =>
        line.UnitPriceGross ?? (line.Id <= 0 && !line.ChangeUnitPriceGross ? automaticPreview : null);

    public static OrderCommercialSummary? Calculate(
        OrderType type,
        OrderStatus status,
        IEnumerable<OrderLineView> lines,
        Func<OrderLineView, decimal?>? automaticPreview = null)
    {
        if (type != OrderType.Customer)
        {
            return null;
        }

        var acceptsRemaining = status is OrderStatus.Draft or OrderStatus.InProgress or OrderStatus.Accepted;
        decimal total = 0m, shipped = 0m, remaining = 0m;
        int missingTotal = 0, missingShipped = 0, missingRemaining = 0;
        var hasPreview = false;
        try
        {
            foreach (var line in lines)
            {
                if (!double.IsFinite(line.QtyOrdered) || !double.IsFinite(line.QtyShipped))
                {
                    return null;
                }

                // Convert to decimal before multiplying by the decimal price snapshot.
                var orderedQty = Math.Max(0m, (decimal)line.QtyOrdered);
                var shippedQty = Math.Max(0m, (decimal)line.QtyShipped);
                var remainingQty = acceptsRemaining ? Math.Max(0m, orderedQty - shippedQty) : 0m;
                var effectiveQty = shippedQty + remainingQty;
                if (effectiveQty == 0m)
                {
                    continue;
                }

                var price = ResolvePrice(line, automaticPreview?.Invoke(line));
                if (!price.HasValue)
                {
                    missingTotal++;
                    if (shippedQty > 0m) missingShipped++;
                    if (remainingQty > 0m) missingRemaining++;
                    continue;
                }

                hasPreview |= line.UnitPriceGross == null;
                total += effectiveQty * price.Value;
                shipped += shippedQty * price.Value;
                remaining += remainingQty * price.Value;
            }
        }
        catch (OverflowException)
        {
            return null;
        }

        // Sum unrounded decimal amounts; format currency to two decimal places at display time.
        return new OrderCommercialSummary(
            new(total, missingTotal),
            new(shipped, missingShipped),
            new(remaining, missingRemaining),
            hasPreview);
    }
}
