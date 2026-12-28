using System.Globalization;
using FlowStock.App;
using FlowStock.Core.Models;

namespace FlowStock.Server.Tests.Wpf;

public sealed class OrderCommercialSummaryTests
{
    private static OrderLineView Line(double ordered, decimal? price, double shipped = 0, long id = 1) =>
        new() { Id = id, QtyOrdered = ordered, QtyShipped = shipped, UnitPriceGross = price };

    private static OrderCommercialSummary Calculate(params OrderLineView[] lines) =>
        OrderCommercialSummary.Calculate(OrderType.Customer, OrderStatus.InProgress, lines)!;

    [Fact]
    public void Owner_example_and_partial_shipment_use_snapshot_gross_price()
    {
        var lines = new[]
        {
            Line(378, 128.10m), Line(1824, 24.40m), Line(4200, 70.15m),
            Line(1890, 131.15m), Line(1824, 37.21m)
        };
        var original = Calculate(lines);
        Assert.Equal(703301.94m, original.Total.KnownValue);
        Assert.Equal(0m, original.Shipped.KnownValue);
        Assert.Equal(original.Total, original.Remaining);
        lines[0].QtyShipped = 100;
        var partial = Calculate(lines);
        Assert.Equal(original.Total, partial.Total);
        Assert.Equal(12810m, partial.Shipped.KnownValue);
        Assert.Equal(690491.94m, partial.Remaining.KnownValue);
    }

    [Theory]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Merged)]
    public void Terminal_order_does_not_count_cancelled_or_unfulfilled_remaining(OrderStatus status)
    {
        var result = OrderCommercialSummary.Calculate(OrderType.Customer, status,
            new[] { Line(6000, 12.34m, 4800), Line(1200, null) })!;
        Assert.Equal(59232m, result.Total.KnownValue);
        Assert.Equal(result.Total, result.Shipped);
        Assert.Equal(new OrderCommercialAmount(0m, 0), result.Remaining);
        Assert.Equal(0, result.Total.MissingPriceLines);
    }

    [Fact]
    public void Overshipment_and_trim_preserve_actual_shipment_and_never_negative_remaining()
    {
        var line = Line(100, 9.99m, 120);
        var result = Calculate(line);
        Assert.Equal(1198.80m, result.Total.KnownValue);
        Assert.Equal(result.Total, result.Shipped);
        Assert.Equal(0m, result.Remaining.KnownValue);
    }

    [Fact]
    public void Unknown_prices_are_partial_per_amount_but_known_zero_is_valid()
    {
        var result = Calculate(Line(10, 5m, 2), Line(3, null), Line(7, 0m, 4));
        Assert.Equal(new OrderCommercialAmount(50m, 1), result.Total);
        Assert.Equal(new OrderCommercialAmount(10m, 0), result.Shipped);
        Assert.Equal(new OrderCommercialAmount(40m, 1), result.Remaining);
        var culture = CultureInfo.GetCultureInfo("ru-RU");
        Assert.EndsWith(" + ?", result.Total.Format(culture));
        Assert.Equal("—", Calculate(Line(3, null)).Total.Format(culture));
        Assert.Equal("0,00 руб.", Calculate(Line(7, 0m)).Total.Format(culture));
        var allShippedUnknown = Calculate(Line(5, null, 5));
        Assert.Equal(1, allShippedUnknown.Shipped.MissingPriceLines);
        Assert.Equal(0, allShippedUnknown.Remaining.MissingPriceLines);
    }

    [Fact]
    public void New_preview_is_display_only_and_never_fills_saved_legacy_price()
    {
        var draft = Line(10, null, id: 0);
        var legacy = Line(2, null, id: 5);
        var preview = OrderCommercialSummary.Calculate(OrderType.Customer, OrderStatus.Draft,
            new[] { draft, legacy }, _ => 1.25m)!;
        Assert.Equal(new OrderCommercialAmount(12.50m, 1), preview.Total);
        Assert.True(preview.HasAutomaticPreview);
        Assert.Null(draft.UnitPriceGross);
        Assert.False(draft.ChangeUnitPriceGross);
        Assert.Null(legacy.UnitPriceGross);
        draft.ChangeUnitPriceGross = true;
        draft.UnitPriceGross = 2m;
        draft.QtyOrdered = 12;
        var edited = OrderCommercialSummary.Calculate(OrderType.Customer, OrderStatus.Draft,
            new[] { draft }, _ => 1.25m)!;
        Assert.Equal(24m, edited.Total.KnownValue);
        Assert.False(edited.HasAutomaticPreview);
        // A fresh canonical server snapshot replaces the estimate after save.
        var saved = Line(12, 1.9m, id: 7);
        Assert.Equal(22.8m, Calculate(saved).Total.KnownValue);
        Assert.Equal(0m, Calculate().Total.KnownValue);
    }

    [Fact]
    public void Decimal_amounts_are_aggregated_before_display_rounding()
    {
        var result = Calculate(Line(0.1, 0.049m), Line(0.1, 0.049m));
        Assert.Equal(0.0098m, result.Total.KnownValue);
        Assert.Equal("0,01 руб.", result.Total.Format(CultureInfo.GetCultureInfo("ru-RU")));
    }

    [Fact]
    public void Internal_and_invalid_quantities_have_no_commercial_summary()
    {
        Assert.Null(OrderCommercialSummary.Calculate(OrderType.Internal, OrderStatus.InProgress,
            new[] { Line(100, 5m) }));
        Assert.Null(OrderCommercialSummary.Calculate(OrderType.Customer, OrderStatus.InProgress,
            new[] { Line(double.NaN, 5m) }));
    }
}
