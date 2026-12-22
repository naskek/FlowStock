using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.ExceptionServices;
using FlowStock.Core.Abstractions;
using FlowStock.Core.Models;
using FlowStock.Data;
using FlowStock.Server;
using FlowStock.Server.Tests.SetOrderStatus.Infrastructure;
using FlowStock.Server.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace FlowStock.Server.Tests.SetOrderStatus;

[Collection(PostgresLocationIntegrationTestCollection.Name)]
public sealed class SetOrderStatusPostgresRegressionTests
{
    [Theory]
    [InlineData(OrderType.Internal, ProductionPalletStatus.Cancelled)]
    [InlineData(OrderType.Internal, ProductionPalletStatus.Planned)]
    [InlineData(OrderType.Internal, ProductionPalletStatus.Printed)]
    [InlineData(OrderType.Customer, ProductionPalletStatus.Planned)]
    [InlineData(OrderType.Customer, ProductionPalletStatus.Printed)]
    public async Task CancelOrder_WithRemovableDraftPrdPalletDocLineTails_Succeeds(OrderType orderType, string palletStatus)
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        await RunInRollbackTransactionAsync(connectionString, async scopedStore =>
        {
            var fixture = SeedOrderWithDraftProductionReceiptPallet(scopedStore, palletStatus, orderType);
            var pallet = Assert.Single(scopedStore.GetProductionPalletsByDoc(fixture.PrdDocId));
            AssertFixturePalletRows(scopedStore, pallet, expectedPresent: true);
            Assert.NotNull(scopedStore.GetHuByCode(fixture.HuCode));
            Assert.Null(pallet.FilledAt);
            Assert.All(pallet.Lines, line =>
            {
                Assert.Equal(0d, line.FilledQty);
                Assert.Null(line.FilledAt);
            });
            if (palletStatus == ProductionPalletStatus.Printed)
            {
                Assert.NotNull(pallet.PrintedAt);
            }

            await using var host = await PostgresOrderStatusHost.StartAsync(scopedStore);
            var payload = await SetOrderStatusHttpApi.ChangeAsync(host.Client, fixture.OrderId, "CANCELLED");

            Assert.True(payload.Ok);
            Assert.Equal(OrderStatus.Cancelled, scopedStore.GetOrder(fixture.OrderId)?.Status);
            Assert.Null(scopedStore.GetDoc(fixture.PrdDocId));
            Assert.Empty(scopedStore.GetDocLines(fixture.PrdDocId));
            Assert.Empty(scopedStore.GetProductionPalletsByDoc(fixture.PrdDocId));
            AssertFixturePalletRows(scopedStore, pallet, expectedPresent: false);
            Assert.Null(scopedStore.GetProductionPalletByHu(fixture.HuCode));
            Assert.Null(scopedStore.GetHuByCode(fixture.HuCode));
            Assert.True((await SetOrderStatusHttpApi.ChangeAsync(host.Client, fixture.OrderId, "CANCELLED")).Ok);
            Assert.Equal(OrderStatus.Cancelled, scopedStore.GetOrder(fixture.OrderId)?.Status);
            Assert.Null(scopedStore.GetDoc(fixture.PrdDocId));
            Assert.NotEqual(fixture.HuCode, scopedStore.CreateProductionPalletHuCode("PRODUCTION-PALLET-PLAN"));
        });
    }

    [Theory]
    [InlineData(OrderType.Internal, ProductionPalletStatus.Planned)]
    [InlineData(OrderType.Internal, ProductionPalletStatus.Printed)]
    [InlineData(OrderType.Customer, ProductionPalletStatus.Printed)]
    public async Task CancelOrder_WithMixedProductionPalletLines_SucceedsWithoutOrphans(OrderType orderType, string palletStatus)
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        await RunInRollbackTransactionAsync(connectionString, async scopedStore =>
        {
            var fixture = SeedOrderWithDraftMixedProductionPallet(scopedStore, orderType);
            var mixed = Assert.Single(scopedStore.GetProductionPalletsByDoc(fixture.PrdDocId));
            if (palletStatus == ProductionPalletStatus.Printed)
            {
                Assert.Equal(1, scopedStore.MarkProductionPalletsPrinted(fixture.OrderId, [mixed.Id], DateTime.UtcNow));
                mixed = Assert.Single(scopedStore.GetProductionPalletsByDoc(fixture.PrdDocId));
                Assert.NotNull(mixed.PrintedAt);
            }
            Assert.Equal(palletStatus, mixed.Status);
            Assert.All(mixed.Lines, line =>
            {
                Assert.Equal(0d, line.FilledQty);
                Assert.Null(line.FilledAt);
            });
            Assert.True(mixed.IsMixedPallet);
            Assert.Equal(2, mixed.Lines.Count);
            Assert.All(mixed.Lines, line => Assert.True(line.DocLineId > 0));
            AssertFixturePalletRows(scopedStore, mixed, expectedPresent: true);

            await using var host = await PostgresOrderStatusHost.StartAsync(scopedStore);
            var payload = await SetOrderStatusHttpApi.ChangeAsync(host.Client, fixture.OrderId, "CANCELLED");

            Assert.True(payload.Ok);
            Assert.Equal(OrderStatus.Cancelled, scopedStore.GetOrder(fixture.OrderId)?.Status);
            Assert.Null(scopedStore.GetDoc(fixture.PrdDocId));
            Assert.Empty(scopedStore.GetDocLines(fixture.PrdDocId));
            Assert.Empty(scopedStore.GetProductionPalletsByDoc(fixture.PrdDocId));
            AssertFixturePalletRows(scopedStore, mixed, expectedPresent: false);
            Assert.Null(scopedStore.GetProductionPalletByHu(fixture.HuCode));
            Assert.Null(scopedStore.GetHuByCode(fixture.HuCode));
            Assert.True((await SetOrderStatusHttpApi.ChangeAsync(host.Client, fixture.OrderId, "CANCELLED")).Ok);
        });
    }

    [Fact]
    public async Task CancelInternalOrder_WithFilledDraftPrdPallet_ReturnsBusinessBadRequest()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        await RunInRollbackTransactionAsync(connectionString, async scopedStore =>
        {
            var fixture = SeedOrderWithDraftProductionReceiptPallet(scopedStore, ProductionPalletStatus.Filled);

            await using var host = await PostgresOrderStatusHost.StartAsync(scopedStore);
            using var response = await host.Client.PostAsJsonAsync(
                $"/api/orders/{fixture.OrderId}/status",
                new SetOrderStatusRequest { Status = "CANCELLED" });

            var payload = await SetOrderStatusHttpApi.ReadApiResultAsync(response, HttpStatusCode.BadRequest);
            Assert.False(payload.Ok);
            Assert.Equal("ORDER_CANCEL_PRD_HAS_PALLET_FACTS", payload.Error);
            Assert.Equal(OrderStatus.InProgress, scopedStore.GetOrder(fixture.OrderId)?.Status);
            Assert.NotNull(scopedStore.GetDoc(fixture.PrdDocId));
        });
    }

    [Theory]
    [InlineData(ProductionPalletStatus.Planned)]
    [InlineData(ProductionPalletStatus.Printed)]
    public async Task CancelInternalOrder_WithDraftPrdLedgerRows_ReturnsBusinessBadRequest(string palletStatus)
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        await RunInRollbackTransactionAsync(connectionString, async scopedStore =>
        {
            var fixture = SeedOrderWithDraftProductionReceiptPallet(scopedStore, palletStatus);
            scopedStore.AddLedgerEntry(new LedgerEntry
            {
                Timestamp = DateTime.UtcNow,
                DocId = fixture.PrdDocId,
                ItemId = fixture.ItemId,
                LocationId = fixture.LocationId,
                QtyDelta = 600,
                HuCode = fixture.HuCode
            });

            await using var host = await PostgresOrderStatusHost.StartAsync(scopedStore);
            using var response = await host.Client.PostAsJsonAsync(
                $"/api/orders/{fixture.OrderId}/status",
                new SetOrderStatusRequest { Status = "CANCELLED" });

            var payload = await SetOrderStatusHttpApi.ReadApiResultAsync(response, HttpStatusCode.BadRequest);
            Assert.False(payload.Ok);
            Assert.Equal("ORDER_CANCEL_PRD_HAS_LEDGER", payload.Error);
            Assert.Equal(OrderStatus.InProgress, scopedStore.GetOrder(fixture.OrderId)?.Status);
            Assert.NotNull(scopedStore.GetDoc(fixture.PrdDocId));
        });
    }

    [Theory]
    [InlineData(OrderType.Internal)]
    [InlineData(OrderType.Customer)]
    public async Task CancelOrder_WithPrintedMixedPalletComponentProgress_IsRejected(OrderType orderType)
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        await RunInRollbackTransactionAsync(connectionString, async scopedStore =>
        {
            var fixture = SeedOrderWithDraftMixedProductionPallet(scopedStore, orderType);
            var mixed = Assert.Single(scopedStore.GetProductionPalletsByDoc(fixture.PrdDocId));
            Assert.Equal(1, scopedStore.MarkProductionPalletsPrinted(fixture.OrderId, [mixed.Id], DateTime.UtcNow));
            Assert.Equal(1, scopedStore.MarkProductionPalletComponentsFilled(mixed.Id, [mixed.Lines[0].Id], DateTime.UtcNow));

            await AssertPalletFactsBlockCancellation(scopedStore, fixture, mixed);
            var unchanged = Assert.Single(scopedStore.GetProductionPalletsByDoc(fixture.PrdDocId));
            Assert.Equal(ProductionPalletStatus.Printed, unchanged.Status);
            Assert.Equal(mixed.Lines[0].PlannedQty, unchanged.Lines.Single(line => line.Id == mixed.Lines[0].Id).FilledQty);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelOrder_WithPrintedPalletFillTimestampAndZeroQty_IsRejected(bool parentTimestamp)
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        await RunInRollbackTransactionAsync(connectionString, async scopedStore =>
        {
            var fixture = SeedOrderWithDraftProductionReceiptPallet(scopedStore, ProductionPalletStatus.Printed);
            var pallet = Assert.Single(scopedStore.GetProductionPalletsByDoc(fixture.PrdDocId));
            var transaction = GetFixtureTransaction(scopedStore);
            using (var command = new NpgsqlCommand(parentTimestamp
                ? "UPDATE production_pallets SET filled_at = @filled_at WHERE id = @id"
                : "UPDATE production_pallet_lines SET filled_at = @filled_at WHERE production_pallet_id = @id",
                transaction.Connection, transaction))
            {
                command.Parameters.AddWithValue("@filled_at", DateTime.UtcNow.ToString("O"));
                command.Parameters.AddWithValue("@id", pallet.Id);
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            await AssertPalletFactsBlockCancellation(scopedStore, fixture, pallet);
            var unchanged = Assert.Single(scopedStore.GetProductionPalletsByDoc(fixture.PrdDocId));
            Assert.Equal(0d, Assert.Single(unchanged.Lines).FilledQty);
            Assert.NotNull(parentTimestamp ? unchanged.FilledAt : Assert.Single(unchanged.Lines).FilledAt);
        });
    }

    [Fact]
    public async Task CancelOrder_WithPrintedPalletLinkedToCorrectionHistory_IsRejected()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        await RunInRollbackTransactionAsync(connectionString, async scopedStore =>
        {
            var fixture = SeedOrderWithDraftProductionReceiptPallet(scopedStore, ProductionPalletStatus.Printed);
            var pallet = Assert.Single(scopedStore.GetProductionPalletsByDoc(fixture.PrdDocId));
            var transaction = GetFixtureTransaction(scopedStore);
            using (var command = new NpgsqlCommand("""
INSERT INTO production_pallet_filling_adjustments
    (action_type, request_id, payload_hash, replacement_pallet_id, replacement_prd_doc_id,
     reason_code, reason_text, created_at)
VALUES ('CORRECT_FILLED', @request_id, 'test', @pallet_id, @doc_id,
        'ERRONEOUS_HU_FILL', 'test audit reference', @created_at);
""", transaction.Connection, transaction))
            {
                command.Parameters.AddWithValue("@request_id", Guid.NewGuid());
                command.Parameters.AddWithValue("@pallet_id", pallet.Id);
                command.Parameters.AddWithValue("@doc_id", fixture.PrdDocId);
                command.Parameters.AddWithValue("@created_at", DateTime.UtcNow.ToString("O"));
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            await AssertPalletFactsBlockCancellation(scopedStore, fixture, pallet);
        });
    }

    [Fact]
    public async Task CancelCustomerOrder_RevalidatesExistingPlansWithoutAllocatingNewReservations()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        await RunInRollbackTransactionAsync(connectionString, async scopedStore =>
        {
            EnsureAtLeastOneLocation(scopedStore);
            var suffix = DateTime.UtcNow.Ticks.ToString();
            var partnerId = scopedStore.AddPartner(new Partner
            {
                Name = $"Plan refresh customer {suffix}", PartnerRole = "CLIENT", CreatedAt = DateTime.UtcNow
            });
            var itemTypeId = scopedStore.AddItemType(new ItemType
            {
                Name = $"Plan refresh {suffix}", Code = $"PLAN-{suffix}", IsActive = true, EnableOrderReservation = true
            });
            var itemId = scopedStore.AddItem(new Item
            {
                Name = $"Plan refresh item {suffix}", BaseUom = "шт", ItemTypeId = itemTypeId, MaxQtyPerHu = 600
            });
            var locationId = scopedStore.GetLocations().First().Id;

            (long OrderId, long LineId) SeedOrder(
                string name, OrderType type = OrderType.Customer,
                OrderStatus status = OrderStatus.InProgress, bool useReservedStock = true)
            {
                var id = scopedStore.AddOrder(new Order
                {
                    OrderRef = $"T-264-{name}-{suffix[^6..]}",
                    Type = type, Status = status, CreatedAt = DateTime.UtcNow,
                    PartnerId = type == OrderType.Customer ? partnerId : null,
                    UseReservedStock = useReservedStock
                });
                var lineId = scopedStore.AddOrderLine(new OrderLine
                {
                    OrderId = id, ItemId = itemId, QtyOrdered = 600,
                    ProductionPurpose = type == OrderType.Customer
                        ? ProductionLinePurpose.CustomerOrder : ProductionLinePurpose.InternalStock
                });
                return (id, lineId);
            }

            void SeedPlan((long OrderId, long LineId) fixture, string? hu)
            {
                scopedStore.ReplaceOrderReceiptPlanLines(fixture.OrderId, [
                    new OrderReceiptPlanLine
                    {
                        OrderId = fixture.OrderId, OrderLineId = fixture.LineId, ItemId = itemId,
                        QtyPlanned = 600, ToHu = hu, ToLocationId = locationId, SortOrder = 0
                    }
                ]);
            }

            var target = SeedOrder("target");
            var reserved = SeedOrder("reserved");
            var empty = SeedOrder("empty");
            var stale = SeedOrder("stale", status: OrderStatus.Cancelled);
            var invalid = SeedOrder("invalid");
            var disabled = SeedOrder("disabled", useReservedStock: false);
            var internalOrder = SeedOrder("internal", type: OrderType.Internal, useReservedStock: false);
            var targetHu = $"HU-T-{suffix}";
            var reservedHu = $"HU-R-{suffix}";
            var disabledHu = $"HU-D-{suffix}";
            var internalHu = $"HU-I-{suffix}";
            SeedPlan(target, targetHu);
            SeedPlan(reserved, reservedHu);
            SeedPlan(stale, $"HU-S-{suffix}");
            SeedPlan(invalid, null); // Legacy plan without a concrete HU must still be visited.
            SeedPlan(disabled, disabledHu);
            SeedPlan(internalOrder, internalHu);

            var scope = Assert.IsAssignableFrom<ICustomerReceiptPlanRefreshScopeStore>(scopedStore);
            var candidates = scope.GetCustomerOrderIdsWithReceiptPlans();
            Assert.Contains(target.OrderId, candidates);
            Assert.Contains(reserved.OrderId, candidates);
            Assert.Contains(stale.OrderId, candidates);
            Assert.Contains(invalid.OrderId, candidates);
            Assert.Contains(disabled.OrderId, candidates);
            Assert.DoesNotContain(empty.OrderId, candidates);
            Assert.DoesNotContain(internalOrder.OrderId, candidates);

            await using var host = await PostgresOrderStatusHost.StartAsync(scopedStore);
            var payload = await SetOrderStatusHttpApi.ChangeAsync(host.Client, target.OrderId, "CANCELLED");
            Assert.True(payload.Ok);
            Assert.Equal(OrderStatus.Cancelled, scopedStore.GetOrder(target.OrderId)?.Status);
            Assert.Empty(scopedStore.GetOrderReceiptPlanLines(target.OrderId));
            Assert.Empty(scopedStore.GetOrderReceiptPlanLines(empty.OrderId));
            Assert.Empty(scopedStore.GetOrderReceiptPlanLines(stale.OrderId));
            Assert.Empty(scopedStore.GetOrderReceiptPlanLines(invalid.OrderId));

            var preserved = Assert.Single(scopedStore.GetOrderReceiptPlanLines(reserved.OrderId));
            Assert.Equal(reservedHu, preserved.ToHu);
            Assert.Equal(reserved.LineId, preserved.OrderLineId);
            Assert.Equal(itemId, preserved.ItemId);
            Assert.Equal(600d, preserved.QtyPlanned);
            Assert.Equal(locationId, preserved.ToLocationId);
            Assert.Equal(disabledHu, Assert.Single(scopedStore.GetOrderReceiptPlanLines(disabled.OrderId)).ToHu);
            Assert.Equal(internalHu, Assert.Single(scopedStore.GetOrderReceiptPlanLines(internalOrder.OrderId)).ToHu);

            var repeated = await SetOrderStatusHttpApi.ChangeAsync(host.Client, target.OrderId, "CANCELLED");
            Assert.True(repeated.Ok);
            Assert.Empty(scopedStore.GetOrderReceiptPlanLines(target.OrderId));
            Assert.Equal(preserved.Id, Assert.Single(scopedStore.GetOrderReceiptPlanLines(reserved.OrderId)).Id);
        });
    }

    private static async Task AssertPalletFactsBlockCancellation(IDataStore scopedStore, DraftPrdPalletFixture fixture, ProductionPallet pallet)
    {
        await using var host = await PostgresOrderStatusHost.StartAsync(scopedStore);
        using var response = await host.Client.PostAsJsonAsync(
            $"/api/orders/{fixture.OrderId}/status",
            new SetOrderStatusRequest { Status = "CANCELLED" });
        var payload = await SetOrderStatusHttpApi.ReadApiResultAsync(response, HttpStatusCode.BadRequest);
        Assert.False(payload.Ok);
        Assert.Equal("ORDER_CANCEL_PRD_HAS_PALLET_FACTS", payload.Error);
        Assert.Equal(OrderStatus.InProgress, scopedStore.GetOrder(fixture.OrderId)?.Status);
        Assert.Equal(DocStatus.Draft, scopedStore.GetDoc(fixture.PrdDocId)?.Status);
        Assert.NotEmpty(scopedStore.GetDocLines(fixture.PrdDocId));
        AssertFixturePalletRows(scopedStore, pallet, expectedPresent: true);
        Assert.NotNull(scopedStore.GetHuByCode(fixture.HuCode));
    }

    private static DraftPrdPalletFixture SeedOrderWithDraftProductionReceiptPallet(
        IDataStore store,
        string palletStatus,
        OrderType orderType = OrderType.Internal)
    {
        EnsureAtLeastOneLocation(store);
        var suffix = DateTime.UtcNow.Ticks.ToString();
        var locationId = store.GetLocations().First().Id;
        var itemId = store.AddItem(new Item
        {
            Name = $"Тестовый полуфабрикат {suffix}",
            BaseUom = "шт",
            MaxQtyPerHu = 600
        });
        var orderRef = $"T-CAN-{suffix[^6..]}";
        var orderId = store.AddOrder(new Order
        {
            OrderRef = orderRef,
            Type = orderType,
            PartnerId = orderType == OrderType.Customer
                ? store.AddPartner(new Partner { Name = $"Test customer {suffix}", PartnerRole = "CLIENT", CreatedAt = DateTime.UtcNow })
                : null,
            Status = OrderStatus.InProgress,
            CreatedAt = DateTime.UtcNow
        });
        var orderLineId = store.AddOrderLine(new OrderLine
        {
            OrderId = orderId,
            ItemId = itemId,
            QtyOrdered = 600,
            ProductionPurpose = orderType == OrderType.Internal ? ProductionLinePurpose.InternalStock : ProductionLinePurpose.CustomerOrder
        });
        var huCode = store.CreateProductionPalletHuCode("PRODUCTION-PALLET-PLAN");
        var docId = store.AddDoc(new Doc
        {
            DocRef = $"PRD-T-{suffix[^6..]}",
            Type = DocType.ProductionReceipt,
            Status = DocStatus.Draft,
            CreatedAt = DateTime.UtcNow,
            OrderId = orderId,
            OrderRef = orderRef
        });
        var docLineId = store.AddDocLine(new DocLine
        {
            DocId = docId,
            OrderLineId = orderLineId,
            ProductionPurpose = orderType == OrderType.Internal ? ProductionLinePurpose.InternalStock : ProductionLinePurpose.CustomerOrder,
            ItemId = itemId,
            Qty = 600,
            ToLocationId = locationId,
            ToHu = huCode
        });

        var pallet = Assert.Single(store.PlanProductionPallets(docId, DateTime.UtcNow));
        Assert.Equal(docLineId, pallet.DocLineId);
        Assert.Equal(orderLineId, pallet.OrderLineId);
        Assert.Equal(orderLineId, Assert.Single(pallet.Lines).OrderLineId);

        if (string.Equals(palletStatus, ProductionPalletStatus.Cancelled, StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal(1, store.CancelProductionPallets([pallet.Id]));
        }
        else if (string.Equals(palletStatus, ProductionPalletStatus.Printed, StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal(1, store.MarkProductionPalletsPrinted(orderId, [pallet.Id], DateTime.UtcNow));
        }
        else if (string.Equals(palletStatus, ProductionPalletStatus.Filled, StringComparison.OrdinalIgnoreCase))
        {
            store.MarkProductionPalletFilled(pallet.Id, DateTime.UtcNow, "TEST-DEVICE");
        }
        else
        {
            Assert.Equal(ProductionPalletStatus.Planned, palletStatus);
        }

        pallet = Assert.Single(store.GetProductionPalletsByDoc(docId));
        Assert.Equal(palletStatus, pallet.Status);
        Assert.Equal(docLineId, pallet.DocLineId);
        Assert.Equal(orderLineId, Assert.Single(pallet.Lines).OrderLineId);

        return new DraftPrdPalletFixture(orderId, docId, itemId, locationId, huCode);
    }

    private static DraftPrdPalletFixture SeedOrderWithDraftMixedProductionPallet(IDataStore store, OrderType orderType)
    {
        EnsureAtLeastOneLocation(store);
        var suffix = DateTime.UtcNow.Ticks.ToString();
        var locationId = store.GetLocations().First().Id;
        var firstItemId = store.AddItem(new Item { Name = $"Тестовый mixed компонент A {suffix}", BaseUom = "шт" });
        var secondItemId = store.AddItem(new Item { Name = $"Тестовый mixed компонент B {suffix}", BaseUom = "шт" });
        var orderRef = $"T-MIX-{suffix[^6..]}";
        var orderId = store.AddOrder(new Order
        {
            OrderRef = orderRef,
            Type = orderType,
            PartnerId = orderType == OrderType.Customer
                ? store.AddPartner(new Partner { Name = $"Test customer {suffix}", PartnerRole = "CLIENT", CreatedAt = DateTime.UtcNow })
                : null,
            Status = OrderStatus.InProgress,
            CreatedAt = DateTime.UtcNow
        });
        var firstOrderLineId = store.AddOrderLine(new OrderLine
        {
            OrderId = orderId,
            ItemId = firstItemId,
            QtyOrdered = 200,
            ProductionPurpose = orderType == OrderType.Internal ? ProductionLinePurpose.InternalStock : ProductionLinePurpose.CustomerOrder,
            ProductionPalletGroup = "MIX-CANCEL"
        });
        var secondOrderLineId = store.AddOrderLine(new OrderLine
        {
            OrderId = orderId,
            ItemId = secondItemId,
            QtyOrdered = 300,
            ProductionPurpose = orderType == OrderType.Internal ? ProductionLinePurpose.InternalStock : ProductionLinePurpose.CustomerOrder,
            ProductionPalletGroup = "MIX-CANCEL"
        });
        var huCode = store.CreateProductionPalletHuCode("PRODUCTION-PALLET-PLAN");
        var docId = store.AddDoc(new Doc
        {
            DocRef = $"PRD-MIX-{suffix[^6..]}",
            Type = DocType.ProductionReceipt,
            Status = DocStatus.Draft,
            CreatedAt = DateTime.UtcNow,
            OrderId = orderId,
            OrderRef = orderRef
        });
        store.AddDocLine(new DocLine
        {
            DocId = docId,
            OrderLineId = firstOrderLineId,
            ProductionPurpose = orderType == OrderType.Internal ? ProductionLinePurpose.InternalStock : ProductionLinePurpose.CustomerOrder,
            ItemId = firstItemId,
            Qty = 200,
            ToLocationId = locationId,
            ToHu = huCode,
            PackSingleHu = true
        });
        store.AddDocLine(new DocLine
        {
            DocId = docId,
            OrderLineId = secondOrderLineId,
            ProductionPurpose = orderType == OrderType.Internal ? ProductionLinePurpose.InternalStock : ProductionLinePurpose.CustomerOrder,
            ItemId = secondItemId,
            Qty = 300,
            ToLocationId = locationId,
            ToHu = huCode,
            PackSingleHu = true
        });

        var pallet = Assert.Single(store.PlanProductionPallets(docId, DateTime.UtcNow));
        Assert.True(pallet.IsMixedPallet);
        Assert.Equal(2, pallet.Lines.Count);
        Assert.All(pallet.Lines, line => Assert.True(line.DocLineId > 0));
        return new DraftPrdPalletFixture(orderId, docId, firstItemId, locationId, huCode);
    }

    private static void AssertFixturePalletRows(IDataStore scopedStore, ProductionPallet pallet, bool expectedPresent)
    {
        // The API and seed run inside the same rollback-only transaction. A second
        // connection cannot observe their uncommitted changes. Inspect the existing
        // transaction in this test helper rather than exposing a raw-SQL runtime API.
        var transaction = GetFixtureTransaction(scopedStore);
        var connection = Assert.IsType<NpgsqlConnection>(transaction.Connection);
        var componentIds = pallet.Lines.Select(line => line.Id).ToArray();
        Assert.True(pallet.Id > 0);
        Assert.NotEmpty(componentIds);
        Assert.All(componentIds, id => Assert.True(id > 0));

        using var command = new NpgsqlCommand("""
SELECT
    (SELECT COUNT(*) FROM production_pallets WHERE id = @pallet_id),
    (SELECT COUNT(*) FROM production_pallet_lines
     WHERE production_pallet_id = @pallet_id OR id = ANY(@component_ids)),
    (SELECT COUNT(*) FROM production_pallet_lines
     WHERE (production_pallet_id = @pallet_id OR id = ANY(@component_ids)) AND doc_line_id IS NULL);
""", connection, transaction);
        command.Parameters.AddWithValue("@pallet_id", pallet.Id);
        command.Parameters.AddWithValue("@component_ids", componentIds);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(expectedPresent ? 1L : 0L, reader.GetInt64(0));
        Assert.Equal(expectedPresent ? (long)componentIds.Length : 0L, reader.GetInt64(1));
        Assert.Equal(0L, reader.GetInt64(2));
    }

    private static NpgsqlTransaction GetFixtureTransaction(IDataStore scopedStore)
    {
        var store = Assert.IsType<PostgresDataStore>(scopedStore);
        var transactionField = typeof(PostgresDataStore).GetField("_transaction", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(transactionField);
        return Assert.IsType<NpgsqlTransaction>(transactionField.GetValue(store));
    }

    private static void EnsureAtLeastOneLocation(IDataStore store)
    {
        if (store.GetLocations().Count > 0)
        {
            return;
        }

        store.AddLocation(new Location
        {
            Code = "FG",
            Name = "Готовая продукция",
            AutoHuDistributionEnabled = true
        });
    }

    private static async Task RunInRollbackTransactionAsync(string connectionString, Func<IDataStore, Task> work)
    {
        var store = new PostgresDataStore(connectionString);
        store.Initialize();

        var exception = await Record.ExceptionAsync(() =>
        {
            store.ExecuteInTransaction(scopedStore =>
            {
                work(scopedStore).GetAwaiter().GetResult();
                throw new RollbackRequestedException();
            });
            return Task.CompletedTask;
        });

        if (exception is RollbackRequestedException)
        {
            return;
        }

        if (exception != null)
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }

        Assert.Fail("Rollback transaction did not request rollback.");
    }

    private static string? ResolvePostgresTestConnectionString()
    {
        foreach (var key in new[]
                 {
                     "FLOWSTOCK_POSTGRES_TEST_CONNECTION",
                     "FLOWSTOCK_POSTGRES_CONNECTION",
                     "POSTGRES_CONNECTION_STRING"
                 })
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        const string fallback =
            "Host=127.0.0.1;Port=5432;Database=flowstock;Username=flowstock;Password=flowstock;Pooling=false;Timeout=2;Command Timeout=30";
        try
        {
            var store = new PostgresDataStore(fallback);
            store.Initialize();
            return fallback;
        }
        catch
        {
            return null;
        }
    }

    private sealed record DraftPrdPalletFixture(
        long OrderId,
        long PrdDocId,
        long ItemId,
        long LocationId,
        string HuCode);

    private sealed class RollbackRequestedException : Exception;

    private sealed class PostgresOrderStatusHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private PostgresOrderStatusHost(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<PostgresOrderStatusHost> StartAsync(IDataStore store)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(OrderStatusEndpoint).Assembly.FullName,
                EnvironmentName = Environments.Production
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(typeof(IDataStore), store);

            var app = builder.Build();
            OrderStatusEndpoint.Map(app);
            await app.StartAsync();

            var addresses = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>();
            var address = addresses?.Addresses.Single();
            if (string.IsNullOrWhiteSpace(address))
            {
                await app.StopAsync();
                await app.DisposeAsync();
                throw new InvalidOperationException("HTTP test host did not expose a listening address.");
            }

            return new PostgresOrderStatusHost(
                app,
                new HttpClient
                {
                    BaseAddress = new Uri(address, UriKind.Absolute)
                });
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}

