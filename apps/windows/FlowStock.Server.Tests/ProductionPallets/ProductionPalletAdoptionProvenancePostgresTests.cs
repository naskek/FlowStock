using FlowStock.Core.Abstractions;
using FlowStock.Core.Models;
using FlowStock.Core.Services;
using FlowStock.Data;
using Npgsql;

namespace FlowStock.Server.Tests.ProductionPallets;

public sealed class ProductionPalletAdoptionProvenancePostgresTests
{
    [Fact]
    public void Migration_DefinesDurableTransferHistoryWithoutOperationalEntityForeignKeys()
    {
        var sql = File.ReadAllText(GetRepoFilePath(
            "deploy",
            "postgres",
            "migrations",
            "V0045__order_coverage_transfer_provenance.sql"));

        Assert.Contains("CREATE TABLE order_coverage_transfers", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE order_coverage_transfer_lines", sql, StringComparison.Ordinal);
        Assert.Contains("REFERENCES order_coverage_transfers(id) ON DELETE CASCADE", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("REFERENCES order_lines", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("REFERENCES production_pallets", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("REFERENCES docs", sql, StringComparison.Ordinal);
        Assert.Contains("PLANNED_PALLET_ADOPTION", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectedAdoption_PersistsMixedLineProvenance_ThatSurvivesSourceLineDeletion()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: true);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();

        var affected = store.AdoptSelectedProductionPallets(
            fixture.TargetPrdDocId,
            fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption()]);

        Assert.Equal(1, affected);
        var transfer = Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId));
        Assert.Equal(OrderCoverageTransferType.PlannedPalletAdoption, transfer.TransferType);
        Assert.Equal(fixture.SourceOrderId, transfer.SourceOrderId);
        Assert.Equal(fixture.TargetOrderId, transfer.TargetOrderId);
        Assert.Equal(fixture.SourcePrdDocId, transfer.SourcePrdDocId);
        Assert.Equal(fixture.TargetPrdDocId, transfer.TargetPrdDocId);
        Assert.Equal(fixture.ProductionPalletId, transfer.ProductionPalletId);
        Assert.Equal(fixture.HuCode, transfer.HuCode);
        Assert.Equal(ProductionPalletStatus.Planned, transfer.PalletStatusAtTransfer);
        Assert.Equal("IN_PROGRESS", transfer.SourceOrderStatus);
        Assert.Equal(100d, transfer.TransferredQty, 6);
        Assert.Equal(2, transfer.Lines.Count);
        Assert.Equal(
            fixture.SourceOrderLineIds.Order().ToArray(),
            transfer.Lines.Select(line => line.SourceOrderLineId).Order().ToArray());
        Assert.All(transfer.Lines, line =>
        {
            Assert.Equal("INTERNAL_STOCK", line.SourceProductionPurpose);
            Assert.Equal("MIX-1", line.SourceProductionPalletGroup);
            Assert.True(
                line.SourceProductionPalletLineId.HasValue
                && line.SourceProductionPalletLineId.Value > 0);
        });

        fixture.DeleteSourceOrderLines();

        var persisted = Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId));
        Assert.Equal(
            fixture.SourceOrderLineIds.Order().ToArray(),
            persisted.Lines.Select(line => line.SourceOrderLineId).Order().ToArray());
        Assert.Equal(new[] { 40d, 60d }, persisted.Lines.Select(line => line.TransferredQty).Order().ToArray());
    }

    [Fact]
    public void SelectedAdoption_RollsBackProvenanceAndOwnershipTogether()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();

        Assert.Throws<RollbackRequestedException>(() =>
            store.ExecuteInTransaction(transactionStore =>
            {
                transactionStore.AdoptSelectedProductionPallets(
                    fixture.TargetPrdDocId,
                    fixture.TargetOrderId,
                    [fixture.BuildSelectedAdoption()]);
                throw new RollbackRequestedException();
            }));

        Assert.Empty(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId));
        var ownership = fixture.ReadPalletOwnership();
        Assert.Equal(fixture.SourceOrderId, ownership.OrderId);
        Assert.Equal(fixture.SourcePrdDocId, ownership.PrdDocId);
        Assert.Equal(fixture.SourceOrderLineIds.Single(), ownership.OrderLineId);
    }

    [Fact]
    public void CustomerCancel_Internal300Adopts100_RestoresExistingSourceDemandTo300()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();
        fixture.SetSingleSourceQty(300);

        store.AdoptSelectedProductionPallets(
            fixture.TargetPrdDocId,
            fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption()]);
        fixture.SetSingleSourceQty(200);
        fixture.DeleteSourcePrdDoc();

        new OrderService(store).CancelOrder(fixture.TargetOrderId);

        var sourceLine = Assert.Single(store.GetOrderLines(fixture.SourceOrderId));
        Assert.Equal(fixture.SourceOrderLineIds.Single(), sourceLine.Id);
        Assert.Equal(300d, sourceLine.QtyOrdered, 6);
        Assert.Equal(OrderStatus.InProgress, store.GetOrder(fixture.SourceOrderId)?.Status);
        var ownership = fixture.ReadPalletOwnership();
        Assert.Equal(fixture.SourceOrderId, ownership.OrderId);
        Assert.Equal(sourceLine.Id, ownership.OrderLineId);
        Assert.Equal(OrderCoverageCompensationKind.ReturnPlan,
            Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId)).CompensationKind);
    }

    [Fact]
    public void CustomerCancel_ReversesMixedPlannedAdoption_RestoresMergedInternalAndIsIdempotent()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: true);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();

        store.AdoptSelectedProductionPallets(
            fixture.TargetPrdDocId,
            fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption()]);
        fixture.ConsumeSourceDemandAndDeleteOperationalSourceRows();

        var ledgerBefore = fixture.CountLedgerRowsForHu();
        new OrderService(store).CancelOrder(fixture.TargetOrderId);

        Assert.Equal(OrderStatus.Cancelled, store.GetOrder(fixture.TargetOrderId)?.Status);
        Assert.Equal(OrderStatus.InProgress, store.GetOrder(fixture.SourceOrderId)?.Status);
        Assert.Equal(new[] { 40d, 60d }, store.GetOrderLines(fixture.SourceOrderId)
            .Select(line => line.QtyOrdered)
            .Order()
            .ToArray());

        var ownership = fixture.ReadPalletOwnership();
        Assert.Equal(fixture.SourceOrderId, ownership.OrderId);
        Assert.NotEqual(fixture.SourcePrdDocId, ownership.PrdDocId);
        Assert.Null(ownership.OrderLineId);
        var restoredPallet = Assert.Single(store.GetProductionPalletsByDoc(ownership.PrdDocId));
        Assert.Equal(fixture.HuCode, restoredPallet.HuCode);
        Assert.Equal(ProductionPalletStatus.Planned, restoredPallet.Status);
        Assert.Null(restoredPallet.PrintedAt);
        Assert.Equal(2, restoredPallet.Lines.Count);
        Assert.All(restoredPallet.Lines, line => Assert.Contains(
            line.OrderLineId,
            store.GetOrderLines(fixture.SourceOrderId).Select(sourceLine => (long?)sourceLine.Id)));

        var transfer = Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId));
        Assert.Equal(OrderCoverageCompensationKind.ReturnPlan, transfer.CompensationKind);
        Assert.NotNull(transfer.CompensatedAt);
        Assert.Equal(ledgerBefore, fixture.CountLedgerRowsForHu());

        new OrderService(store).CancelOrder(fixture.TargetOrderId);
        Assert.Equal(new[] { 40d, 60d }, store.GetOrderLines(fixture.SourceOrderId)
            .Select(line => line.QtyOrdered)
            .Order()
            .ToArray());
        Assert.Equal(ledgerBefore, fixture.CountLedgerRowsForHu());
    }

    [Fact]
    public void CustomerCancel_ReversesPrintedAdoption_PreservesHuAndInvalidatesPrintState()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();
        var printedAt = new DateTime(2042, 1, 2, 10, 30, 0, DateTimeKind.Utc);
        fixture.SetPalletPrinted(printedAt);

        store.AdoptSelectedProductionPallets(
            fixture.TargetPrdDocId,
            fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption(ProductionPalletStatus.Printed)]);
        fixture.ConsumeSourceDemandAndDeleteOperationalSourceRows();

        new OrderService(store).CancelOrder(fixture.TargetOrderId);

        var ownership = fixture.ReadPalletOwnership();
        var pallet = Assert.Single(store.GetProductionPalletsByDoc(ownership.PrdDocId));
        Assert.Equal(fixture.HuCode, pallet.HuCode);
        Assert.Equal(ProductionPalletStatus.Planned, pallet.Status);
        Assert.Null(pallet.PrintedAt);

        var transfer = Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId));
        Assert.Equal(ProductionPalletStatus.Printed, transfer.PalletStatusAtTransfer);
        Assert.NotNull(transfer.PrintedAtAtTransfer);
        Assert.Equal(OrderCoverageCompensationKind.ReturnPlan, transfer.CompensationKind);
        Assert.Equal(0, fixture.CountLedgerRowsForHu());
    }

    [Fact]
    public void CustomerQtyDecrease_ReturnsWholeAdoptedTransferBeforeQtyValidation()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();

        store.AdoptSelectedProductionPallets(
            fixture.TargetPrdDocId,
            fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption()]);
        fixture.ConsumeSourceDemandAndDeleteOperationalSourceRows();

        var targetOrder = store.GetOrder(fixture.TargetOrderId)!;
        var targetLine = Assert.Single(store.GetOrderLines(fixture.TargetOrderId));
        new OrderService(store).UpdateOrder(
            targetOrder.Id,
            targetOrder.OrderRef,
            fixture.TargetPartnerId,
            targetOrder.DueDate,
            targetOrder.Comment,
            [
                new OrderLineView
                {
                    Id = targetLine.Id,
                    ItemId = targetLine.ItemId,
                    QtyOrdered = 50,
                    ProductionPurpose = ProductionLinePurpose.CustomerOrder
                }
            ],
            OrderType.Customer);

        Assert.Equal(50d, Assert.Single(store.GetOrderLines(fixture.TargetOrderId)).QtyOrdered, 6);
        Assert.Equal(100d, Assert.Single(store.GetOrderLines(fixture.SourceOrderId)).QtyOrdered, 6);
        var ownership = fixture.ReadPalletOwnership();
        Assert.Equal(fixture.SourceOrderId, ownership.OrderId);
        var transfer = Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId));
        Assert.Equal(OrderCoverageCompensationKind.ReturnPlan, transfer.CompensationKind);
        Assert.Equal(OrderStatus.InProgress, store.GetOrder(fixture.SourceOrderId)?.Status);
    }

    [Fact]
    public void CustomerQtyChange_UsesServerNormalizedReservationQtyForReturnPlanDecision()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();

        store.AdoptSelectedProductionPallets(
            fixture.TargetPrdDocId,
            fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption()]);
        fixture.ConsumeSourceDemandAndDeleteOperationalSourceRows();

        var targetLine = Assert.Single(store.GetOrderLines(fixture.TargetOrderId));
        var reservedHu = $"{fixture.Token}-RESERVED";
        fixture.SeedTargetReservation(targetLine.Id, targetLine.ItemId, 60, reservedHu);
        var targetOrder = store.GetOrder(fixture.TargetOrderId)!;

        new OrderService(store).UpdateOrder(
            targetOrder.Id,
            targetOrder.OrderRef,
            fixture.TargetPartnerId,
            targetOrder.DueDate,
            targetOrder.Comment,
            [
                new OrderLineView
                {
                    Id = targetLine.Id,
                    ItemId = targetLine.ItemId,
                    QtyOrdered = 120,
                    ProductionPurpose = ProductionLinePurpose.CustomerOrder
                }
            ],
            OrderType.Customer,
            customerReservedHuSelectionsByOrderLineId:
                new Dictionary<long, IReadOnlyList<string>>
                {
                    [targetLine.Id] = [reservedHu]
                });

        Assert.Equal(60d, Assert.Single(store.GetOrderLines(fixture.TargetOrderId)).QtyOrdered, 6);
        Assert.Equal(100d, Assert.Single(store.GetOrderLines(fixture.SourceOrderId)).QtyOrdered, 6);
        Assert.Equal(fixture.SourceOrderId, fixture.ReadPalletOwnership().OrderId);
        Assert.Equal(
            OrderCoverageCompensationKind.ReturnPlan,
            Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId)).CompensationKind);
    }

    [Fact]
    public void CustomerCancel_BlocksReturnPlanOnUnexpectedLedgerItemForSamePrdAndHu()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();

        store.AdoptSelectedProductionPallets(
            fixture.TargetPrdDocId,
            fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption()]);
        fixture.ConsumeSourceDemandAndDeleteOperationalSourceRows();
        fixture.AddUnexpectedLedgerForTargetHu();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            new OrderService(store).CancelOrder(fixture.TargetOrderId));

        Assert.Contains("паллета уже изменилась", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(fixture.TargetOrderId, fixture.ReadPalletOwnership().OrderId);
        Assert.Equal(OrderStatus.InProgress, store.GetOrder(fixture.TargetOrderId)?.Status);
        Assert.Equal(OrderStatus.Merged, store.GetOrder(fixture.SourceOrderId)?.Status);
        Assert.Null(Assert.Single(
            store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId)).CompensationKind);
    }

    [Fact]
    public void CustomerLineDelete_ReturnsWholeMixedAdoptedTransfer()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: true);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();

        store.AdoptSelectedProductionPallets(
            fixture.TargetPrdDocId,
            fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption()]);
        fixture.ConsumeSourceDemandAndDeleteOperationalSourceRows();

        var targetOrder = store.GetOrder(fixture.TargetOrderId)!;
        var remainingTargetLine = store.GetOrderLines(fixture.TargetOrderId)
            .OrderBy(line => line.Id)
            .Last();
        new OrderService(store).UpdateOrder(
            targetOrder.Id,
            targetOrder.OrderRef,
            fixture.TargetPartnerId,
            targetOrder.DueDate,
            targetOrder.Comment,
            [
                new OrderLineView
                {
                    Id = remainingTargetLine.Id,
                    ItemId = remainingTargetLine.ItemId,
                    QtyOrdered = remainingTargetLine.QtyOrdered,
                    ProductionPurpose = ProductionLinePurpose.CustomerOrder
                }
            ],
            OrderType.Customer);

        var targetLines = store.GetOrderLines(fixture.TargetOrderId);
        Assert.Single(targetLines);
        Assert.Equal(remainingTargetLine.Id, targetLines[0].Id);
        Assert.Equal(new[] { 40d, 60d }, store.GetOrderLines(fixture.SourceOrderId)
            .Select(line => line.QtyOrdered)
            .Order()
            .ToArray());
        Assert.Equal(fixture.SourceOrderId, fixture.ReadPalletOwnership().OrderId);
        Assert.Equal(
            OrderCoverageCompensationKind.ReturnPlan,
            Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId)).CompensationKind);
    }

    [Fact]
    public void CustomerCancel_RejectsAdoptedFilledPalletWithoutConfirmedLedger()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();
        fixture.SetSingleSourceQty(200);
        store.UpdateOrderLineQty(fixture.TargetOrderLineIdsByItemId.Values.Single(), 200);
        var future = fixture.AddSecondSourcePallet();

        store.AdoptSelectedProductionPallets(
            fixture.TargetPrdDocId,
            fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption(palletId: future.Id, huCode: future.Hu), fixture.BuildSelectedAdoption()]);
        fixture.ConsumeSourceDemandAndDeleteOperationalSourceRows();
        fixture.SetCurrentPalletStatus(ProductionPalletStatus.Filled);

        Assert.Throws<InvalidOperationException>(() =>
            new OrderService(store).CancelOrder(fixture.TargetOrderId));

        Assert.Equal(OrderStatus.InProgress, store.GetOrder(fixture.TargetOrderId)?.Status);
        Assert.Equal(OrderStatus.Merged, store.GetOrder(fixture.SourceOrderId)?.Status);
        var transfers = store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId);
        Assert.Equal(2, transfers.Count);
        Assert.All(transfers, transfer =>
        {
            Assert.Null(transfer.CompensationKind);
            Assert.Null(transfer.CompensatedAt);
        });
        Assert.Empty(store.GetOrderLines(fixture.SourceOrderId));
        Assert.Empty(store.GetDocsByOrder(fixture.SourceOrderId));
        Assert.Equal(fixture.TargetOrderId, store.GetProductionPalletByHu(future.Hu)?.OrderId);
        Assert.Empty(store.GetProducedCoverageCreditsByOrderLine(fixture.SourceOrderId));
    }

    [Fact]
    public void CustomerCancel_ReleasesCompletedAdoptionAndReturnsOnlyFuturePlan()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null) return;

        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();
        fixture.SetSingleSourceQty(300);
        var itemId = fixture.TargetOrderLineIdsByItemId.Keys.Single();
        store.UpdateOrderLineQty(fixture.TargetOrderLineIdsByItemId[itemId], 300);
        var second = fixture.AddSecondSourcePallet();
        store.AdoptSelectedProductionPallets(fixture.TargetPrdDocId, fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption(), fixture.BuildSelectedAdoption(palletId: second.Id, huCode: second.Hu)]);
        fixture.SetSingleSourceQty(100);
        fixture.DeleteSourcePrdDoc();
        store.MarkProductionPalletsPrinted(fixture.TargetOrderId, [second.Id], DateTime.UtcNow);
        var filledDocId = fixture.CompleteAdoptedInDedicatedReceipt(store);
        var own = fixture.CompleteOrdinaryTargetPallet(store);
        var receiptQty = store.GetLedgerQtyByDocItemHu(filledDocId, itemId, fixture.HuCode);
        var ledgerCount = store.CountLedgerEntriesByDocId(filledDocId);
        Assert.Equal(100d, receiptQty, 6);
        Assert.Contains(fixture.HuCode, store.GetReservedOrderReceiptHuCodes(), StringComparer.OrdinalIgnoreCase);

        var service = new OrderService(store);
        service.CancelOrder(fixture.TargetOrderId);
        service.CancelOrder(fixture.TargetOrderId); // retry must not duplicate demand or credit

        Assert.Equal(OrderStatus.Cancelled, store.GetOrder(fixture.TargetOrderId)?.Status);
        Assert.Equal(OrderStatus.InProgress, store.GetOrder(fixture.SourceOrderId)?.Status);
        var sourceLine = Assert.Single(store.GetOrderLines(fixture.SourceOrderId));
        Assert.Equal(300d, sourceLine.QtyOrdered, 6);
        var remaining = Assert.Single(store.GetOrderReceiptRemaining(fixture.SourceOrderId));
        Assert.Equal(100d, remaining.QtyReceived, 6);
        Assert.Equal(200d, remaining.QtyRemaining, 6);
        Assert.Equal(100d, store.GetProducedCoverageCreditsByOrderLine(fixture.SourceOrderId)[sourceLine.Id], 6);
        Assert.Equal(100d, store.GetFilledProductionPalletQtyByOrderLine(sourceLine.Id), 6);
        var readModel = Assert.Single(store.GetOrderLineViewsByOrderIds([fixture.SourceOrderId])[fixture.SourceOrderId]);
        Assert.Equal(100d, readModel.QtyProduced, 6);
        Assert.Equal(200d, readModel.QtyRemaining, 6);
        var need = Assert.Single(store.GetProductionNeedRows(true).Where(row => row.ItemId == itemId));
        Assert.Equal(200d, need.OpenInternalOrderQty, 6);
        Assert.Equal(200d, need.FreeStockQty, 6);
        var warehouse = Assert.Single(store.GetWarehouseProductionStateInternalOrdersByItem()[itemId]);
        Assert.Equal(200d, warehouse.RemainingQty, 6);
        Assert.Equal(100d, warehouse.ProducedQty, 6);
        Assert.Equal(ledgerCount, store.CountLedgerEntriesByDocId(filledDocId));
        Assert.Equal(receiptQty, store.GetLedgerQtyByDocItemHu(filledDocId, itemId, fixture.HuCode), 6);
        Assert.Equal(DocStatus.Closed, store.GetDoc(filledDocId)?.Status);
        var filled = store.GetProductionPalletByHu(fixture.HuCode)!;
        Assert.Equal(filledDocId, filled.PrdDocId);
        Assert.Equal(fixture.TargetOrderId, filled.OrderId); // immutable historical ownership
        Assert.Equal(ProductionPalletStatus.Filled, filled.Status);
        Assert.Equal(DocStatus.Closed, store.GetDoc(own.DocId)?.Status);
        Assert.Equal(100d, store.GetLedgerQtyByDocItemHu(own.DocId, itemId, own.Hu), 6);
        Assert.Equal(OperationalHuSemanticCode.OnStock,
            Assert.IsType<HuOperatorOperationalClassification>(HuOperatorClassifier.Classify(store.GetForHu(own.Hu)!)).StateCode);
        var returned = store.GetProductionPalletByHu(second.Hu)!;
        Assert.Equal(fixture.SourceOrderId, returned.OrderId);
        Assert.Equal(ProductionPalletStatus.Planned, returned.Status);
        Assert.Null(returned.PrintedAt);
        var classification = Assert.IsType<HuOperatorOperationalClassification>(HuOperatorClassifier.Classify(store.GetForHu(fixture.HuCode)!));
        Assert.Equal(OperationalHuSemanticCode.OnStock, classification.StateCode);
        Assert.DoesNotContain(fixture.HuCode, store.GetReservedOrderReceiptHuCodes(), StringComparer.OrdinalIgnoreCase);
        var candidate = Assert.Single(store.GetHuReservationCandidateSources(null, [itemId], [])
            .Where(row => string.Equals(row.HuCode, fixture.HuCode, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(100d, candidate.Qty, 6);
        Assert.Null(candidate.ReservedByOrderId);
        var transfers = store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId);
        Assert.Equal(OrderCoverageCompensationKind.ReleaseProduced, transfers.Single(row => row.ProductionPalletId == fixture.ProductionPalletId).CompensationKind);
        Assert.Equal(OrderCoverageCompensationKind.ReturnPlan, transfers.Single(row => row.ProductionPalletId == second.Id).CompensationKind);

        // Historical pallet ownership must not prevent a new full-HU reservation.
        var (nextOrderId, nextLineId) = fixture.AddRebindingCustomer(store, itemId);
        var applied = new OrderHuBindingApplyFinalService(store).ApplyFinal(nextOrderId, new OrderHuBindingApplyFinalRequest
        {
            Mode = OrderHuBindingApplyFinalRequest.ReplaceFinalSelectionMode,
            Lines = [new OrderHuBindingApplyFinalLineRequest
            {
                OrderLineId = nextLineId,
                ExpectedBoundHuCodes = [],
                FinalHuCodes = [fixture.HuCode]
            }]
        });
        Assert.True(applied.Ok);
        Assert.Equal(100d, Assert.Single(applied.AppliedLines).ReservedQty, 6);
        Assert.Equal(100d, Assert.Single(store.GetOrderReceiptPlanLines(nextOrderId)).QtyPlanned, 6);
        Assert.Equal(ledgerCount, store.CountLedgerEntriesByDocId(filledDocId));
        Assert.Equal(100d, store.GetProducedCoverageCreditsByOrderLine(fixture.SourceOrderId)[sourceLine.Id], 6);
    }

    [Fact]
    public void CustomerCancel_CompletedMixedAdoptionRestoresDeletedSourceLinesAsProducedWithoutNewPrd()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null) return;

        using var fixture = AdoptionFixture.Create(connectionString, mixed: true);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();
        store.AdoptSelectedProductionPallets(fixture.TargetPrdDocId, fixture.TargetOrderId, [fixture.BuildSelectedAdoption()]);
        fixture.ConsumeSourceDemandAndDeleteOperationalSourceRows();
        var filledDocId = fixture.CompleteAdoptedInDedicatedReceipt(store);

        new OrderService(store).CancelOrder(fixture.TargetOrderId);

        Assert.Equal(OrderStatus.Cancelled, store.GetOrder(fixture.TargetOrderId)?.Status);
        Assert.Equal(OrderStatus.Shipped, store.GetOrder(fixture.SourceOrderId)?.Status);
        Assert.Equal("SHIPPED", fixture.ReadRawSourceStatus());
        Assert.Empty(store.GetDocsByOrder(fixture.SourceOrderId));
        Assert.Equal(new[] { 40d, 60d }, store.GetOrderLines(fixture.SourceOrderId).Select(line => line.QtyOrdered).Order().ToArray());
        Assert.All(store.GetOrderReceiptRemaining(fixture.SourceOrderId), line =>
        {
            Assert.Equal(line.QtyOrdered, line.QtyReceived, 6);
            Assert.Equal(0d, line.QtyRemaining, 6);
        });
        Assert.Equal(2, store.CountLedgerEntriesByDocId(filledDocId));
        Assert.Equal(OperationalHuSemanticCode.OnStock,
            Assert.IsType<HuOperatorOperationalClassification>(HuOperatorClassifier.Classify(store.GetForHu(fixture.HuCode)!)).StateCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void SelectedCancelPlan_ReturnsOnlyAdoptedHu_PreservesCustomerDemandAndIsIdempotent(bool mixed, bool printed)
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null) return;

        using var fixture = AdoptionFixture.Create(connectionString, mixed);
        using var unrelated = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();
        if (printed)
            fixture.SetPalletPrinted(new DateTime(2042, 1, 2, 10, 30, 0, DateTimeKind.Utc));

        store.AdoptSelectedProductionPallets(fixture.TargetPrdDocId, fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption(printed ? ProductionPalletStatus.Printed : ProductionPalletStatus.Planned)]);
        fixture.ConsumeSourceDemandAndDeleteOperationalSourceRows();
        var ownPallet = fixture.AddOrdinaryTargetPallet();
        var service = new ProductionPalletService(store);
        var targetQtyBefore = store.GetOrderLines(fixture.TargetOrderId).Select(line => line.QtyOrdered).ToArray();
        var options = service.GetCancelPlanOptions(fixture.TargetOrderId);
        Assert.Contains(fixture.Token + "-source", Assert.Single(options.Rows,
            row => row.PalletId == fixture.ProductionPalletId).ReturnPlanWarning);
        Assert.Null(Assert.Single(options.Rows, row => row.PalletId == ownPallet).ReturnPlanWarning);
        Assert.Empty(store.GetOrderLines(fixture.SourceOrderId)); // preview is read-only

        var outcome = service.CancelOrderPlan(fixture.TargetOrderId,
            [fixture.ProductionPalletId, unrelated.ProductionPalletId, fixture.ProductionPalletId]);
        Assert.Equal(new[] { fixture.ProductionPalletId }, outcome.RemovedPalletIds);
        Assert.Equal(new[] { unrelated.ProductionPalletId }, outcome.SkippedPalletIds);
        Assert.Equal(1, outcome.RemovedPalletCount);
        Assert.Equal(mixed ? 2 : 1, outcome.RemovedLineCount);
        Assert.Equal(targetQtyBefore, store.GetOrderLines(fixture.TargetOrderId).Select(line => line.QtyOrdered).ToArray());
        Assert.Equal(ownPallet, Assert.Single(store.GetProductionPalletsByDoc(fixture.TargetPrdDocId)).Id);
        Assert.Equal(unrelated.SourceOrderId, unrelated.ReadPalletOwnership().OrderId);
        Assert.Equal(mixed ? new[] { 40d, 60d } : new[] { 100d },
            store.GetOrderLines(fixture.SourceOrderId).Select(line => line.QtyOrdered).Order().ToArray());
        var ownership = fixture.ReadPalletOwnership();
        Assert.Equal(fixture.SourceOrderId, ownership.OrderId);
        var returned = Assert.Single(store.GetProductionPalletsByDoc(ownership.PrdDocId));
        Assert.Equal(fixture.ProductionPalletId, returned.Id);
        Assert.Equal(fixture.HuCode, returned.HuCode);
        Assert.Equal(ProductionPalletStatus.Planned, returned.Status);
        Assert.Null(returned.PrintedAt);
        Assert.Equal(mixed ? 2 : 1, returned.Lines.Count);
        Assert.Equal(OrderStatus.InProgress, store.GetOrder(fixture.SourceOrderId)?.Status);
        Assert.Equal(OrderCoverageCompensationKind.ReturnPlan,
            Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId)).CompensationKind);
        Assert.Equal(0, fixture.CountLedgerRowsForHu());

        Assert.Empty(service.CancelOrderPlan(fixture.TargetOrderId, [fixture.ProductionPalletId]).RemovedPalletIds);
        Assert.Equal(ownPallet, Assert.Single(store.GetProductionPalletsByDoc(fixture.TargetPrdDocId)).Id);
        // Later ordinary CUSTOMER cancellation must not try to reverse the already returned HU again.
        service.CancelOrderPlan(fixture.TargetOrderId, [ownPallet]);
        new OrderService(store).CancelOrder(fixture.TargetOrderId);
        Assert.Equal(mixed ? new[] { 40d, 60d } : new[] { 100d },
            store.GetOrderLines(fixture.SourceOrderId).Select(line => line.QtyOrdered).Order().ToArray());
        Assert.Equal(0, fixture.CountLedgerRowsForHu());
    }

    [Fact]
    public void SelectedCancelPlan_ReturnsOnlyOneOfTwoAdoptedHus()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null) return;
        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();
        fixture.SetSingleSourceQty(300);
        store.UpdateOrderLineQty(fixture.TargetOrderLineIdsByItemId.Values.Single(), 200);
        var second = fixture.AddSecondSourcePallet();
        store.AdoptSelectedProductionPallets(fixture.TargetPrdDocId, fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption(), fixture.BuildSelectedAdoption(palletId: second.Id, huCode: second.Hu)]);
        fixture.SetSingleSourceQty(100);
        var service = new ProductionPalletService(store);

        // A direct datastore DELETE must not orphan the active transfer.
        Assert.Empty(store.DeleteProductionPalletPlanPallets([fixture.ProductionPalletId]).RemovedPalletIds);
        var result = service.CancelOrderPlan(fixture.TargetOrderId, [fixture.ProductionPalletId]);
        Assert.Equal(new[] { fixture.ProductionPalletId }, result.RemovedPalletIds);
        Assert.Equal(200d, Assert.Single(store.GetOrderLines(fixture.SourceOrderId)).QtyOrdered, 6);
        Assert.Equal(200d, Assert.Single(store.GetOrderLines(fixture.TargetOrderId)).QtyOrdered, 6);
        Assert.Equal(second.Id, Assert.Single(store.GetProductionPalletsByDoc(fixture.TargetPrdDocId)).Id);
        Assert.Equal(1, store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId)
            .Count(transfer => transfer.CompensationKind == OrderCoverageCompensationKind.ReturnPlan));
        Assert.Null(Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId),
            transfer => transfer.ProductionPalletId == second.Id).CompensationKind);
        new OrderService(store).CancelOrder(fixture.TargetOrderId);
        Assert.Equal(300d, Assert.Single(store.GetOrderLines(fixture.SourceOrderId)).QtyOrdered, 6);
        Assert.Equal(2, store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId)
            .Count(transfer => transfer.CompensationKind == OrderCoverageCompensationKind.ReturnPlan));
        Assert.Equal(0, fixture.CountLedgerRowsForHu());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReturnPlan_ReopensCompletedInternalButPreservesClosedReceipt(bool cancelCustomer)
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null) return;

        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();
        fixture.SetSingleSourceQty(300);
        store.AdoptSelectedProductionPallets(fixture.TargetPrdDocId, fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption()]);
        fixture.SetSingleSourceQty(200);
        var completedHu = fixture.CompleteSourceRemainder(200);
        new OrderService(store).RefreshPersistedStatus(fixture.SourceOrderId);
        Assert.Equal("SHIPPED", fixture.ReadRawSourceStatus());
        var sourceBefore = Assert.Single(store.GetDocLines(fixture.SourcePrdDocId));
        var service = new ProductionPalletService(store);
        var option = Assert.Single(service.GetCancelPlanOptions(fixture.TargetOrderId).Rows);
        Assert.True(option.IsSelectable);
        Assert.Contains("снова открыт", option.ReturnPlanWarning);
        Assert.Contains("Выполненный", option.ReturnPlanWarning);

        if (cancelCustomer)
            new OrderService(store).CancelOrder(fixture.TargetOrderId);
        else
            Assert.Equal(1, service.CancelOrderPlan(fixture.TargetOrderId, [fixture.ProductionPalletId]).RemovedPalletCount);

        Assert.Equal("IN_PROGRESS", fixture.ReadRawSourceStatus());
        var source = store.GetOrder(fixture.SourceOrderId);
        Assert.Equal(OrderStatus.InProgress, source?.Status);
        Assert.Null(source!.ShippedAt);
        Assert.Equal(300d, Assert.Single(store.GetOrderLines(fixture.SourceOrderId)).QtyOrdered, 6);
        Assert.Equal(100d, Assert.Single(store.GetOrderLines(fixture.TargetOrderId)).QtyOrdered, 6);
        Assert.Equal(DocStatus.Closed, store.GetDoc(fixture.SourcePrdDocId)?.Status);
        Assert.Equal(sourceBefore.Id, Assert.Single(store.GetDocLines(fixture.SourcePrdDocId)).Id);
        Assert.Equal(200d, Assert.Single(store.GetDocLines(fixture.SourcePrdDocId)).Qty, 6);
        Assert.Equal(200d, store.GetLedgerQtyByDocItemHu(fixture.SourcePrdDocId, sourceBefore.ItemId, completedHu), 6);
        var ownership = fixture.ReadPalletOwnership();
        Assert.Equal(fixture.SourceOrderId, ownership.OrderId);
        Assert.NotEqual(fixture.SourcePrdDocId, ownership.PrdDocId);
        Assert.Equal(DocStatus.Draft, store.GetDoc(ownership.PrdDocId)?.Status);
        Assert.Equal(ProductionPalletStatus.Planned, Assert.Single(store.GetProductionPalletsByDoc(ownership.PrdDocId)).Status);
        Assert.Equal(OrderCoverageCompensationKind.ReturnPlan,
            Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId)).CompensationKind);
        Assert.Equal(0, fixture.CountLedgerRowsForHu());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectedCancelPlan_CancelledSourceOrFilledHu_CannotBeDeleted(bool filled)
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null) return;

        using var fixture = AdoptionFixture.Create(connectionString, mixed: false);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();
        store.AdoptSelectedProductionPallets(fixture.TargetPrdDocId, fixture.TargetOrderId,
            [fixture.BuildSelectedAdoption()]);
        fixture.ConsumeSourceDemandAndDeleteOperationalSourceRows();
        if (filled)
            fixture.SetCurrentPalletStatus(ProductionPalletStatus.Filled);
        else
            store.UpdateOrderStatus(fixture.SourceOrderId, OrderStatus.Cancelled);

        var service = new ProductionPalletService(store);
        Assert.False(Assert.Single(service.GetCancelPlanOptions(fixture.TargetOrderId).Rows).IsSelectable);
        if (filled)
            Assert.Empty(service.CancelOrderPlan(fixture.TargetOrderId, [fixture.ProductionPalletId]).RemovedPalletIds);
        else
            Assert.Throws<InvalidOperationException>(() =>
                service.CancelOrderPlan(fixture.TargetOrderId, [fixture.ProductionPalletId]));
        Assert.Empty(store.DeleteProductionPalletPlanPallets([fixture.ProductionPalletId]).RemovedPalletIds);
        Assert.Empty(store.GetOrderLines(fixture.SourceOrderId));
        Assert.Equal(fixture.TargetOrderId, fixture.ReadPalletOwnership().OrderId);
        Assert.Null(Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId)).CompensationKind);
        Assert.Equal(0, fixture.CountLedgerRowsForHu());
    }

    [Fact]
    public void LegacyWholePlanAdoption_PersistsTheSameProvenanceShape()
    {
        var connectionString = ResolvePostgresTestConnectionString();
        if (connectionString == null)
        {
            return;
        }

        using var fixture = AdoptionFixture.Create(connectionString, mixed: true);
        var store = new PostgresDataStore(connectionString);
        store.Initialize();

        var result = store.AdoptProductionPalletPlan(
            fixture.SourcePrdDocId,
            fixture.TargetPrdDocId,
            fixture.SourceOrderId,
            fixture.TargetOrderId,
            fixture.TargetOrderLineIdsByItemId);

        Assert.True(result.Success);
        var transfer = Assert.Single(store.GetOrderCoverageTransfersByTargetOrder(fixture.TargetOrderId));
        Assert.Equal(fixture.ProductionPalletId, transfer.ProductionPalletId);
        Assert.Equal(100d, transfer.TransferredQty, 6);
        Assert.Equal(2, transfer.Lines.Count);
        Assert.Equal(
            fixture.TargetOrderLineIdsByItemId.Values.Order().ToArray(),
            transfer.Lines.Select(line => line.TargetOrderLineId).Order().ToArray());
    }

    private static string GetRepoFilePath(params string[] parts)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            var candidate = Path.Combine(new[] { current.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"Repository file not found: {string.Join('/', parts)}");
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
                return value;
            }
        }

        return null;
    }

    private sealed class RollbackRequestedException : Exception;

    private sealed class AdoptionFixture : IDisposable
    {
        private readonly string _connectionString;
        private readonly long _locationId;
        private readonly long _targetPartnerId;
        private readonly long[] _itemIds;
        private readonly List<long> _extraItemIds = new();
        private readonly List<long> _extraOrderIds = new();
        private readonly long[] _sourceDocLineIds;

        private AdoptionFixture(
            string connectionString,
            string token,
            long sourceOrderId,
            long targetOrderId,
            long[] sourceOrderLineIds,
            Dictionary<long, long> targetOrderLineIdsByItemId,
            long sourcePrdDocId,
            long targetPrdDocId,
            long productionPalletId,
            long locationId,
            long targetPartnerId,
            long[] itemIds,
            long[] sourceDocLineIds,
            string huCode)
        {
            _connectionString = connectionString;
            Token = token;
            SourceOrderId = sourceOrderId;
            TargetOrderId = targetOrderId;
            SourceOrderLineIds = sourceOrderLineIds;
            TargetOrderLineIdsByItemId = targetOrderLineIdsByItemId;
            SourcePrdDocId = sourcePrdDocId;
            TargetPrdDocId = targetPrdDocId;
            ProductionPalletId = productionPalletId;
            _locationId = locationId;
            _targetPartnerId = targetPartnerId;
            _itemIds = itemIds;
            _sourceDocLineIds = sourceDocLineIds;
            HuCode = huCode;
        }

        public string Token { get; }
        public long SourceOrderId { get; }
        public long TargetOrderId { get; }
        public long[] SourceOrderLineIds { get; }
        public Dictionary<long, long> TargetOrderLineIdsByItemId { get; }
        public long SourcePrdDocId { get; }
        public long TargetPrdDocId { get; }
        public long ProductionPalletId { get; }
        public long TargetPartnerId => _targetPartnerId;
        public string HuCode { get; }

        public static AdoptionFixture Create(string connectionString, bool mixed)
        {
            var token = $"prov-{Guid.NewGuid():N}";
            var huCode = $"{token}-HU";
            using var connection = new NpgsqlConnection(connectionString);
            connection.Open();

            long Scalar(string sql, params (string Name, object Value)[] parameters)
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                foreach (var parameter in parameters)
                {
                    command.Parameters.AddWithValue(parameter.Name, parameter.Value);
                }

                return Convert.ToInt64(command.ExecuteScalar());
            }

            var item1 = Scalar(
                "INSERT INTO items(name, barcode) VALUES (@name, @barcode) RETURNING id;",
                ("name", $"{token}-item-1"),
                ("barcode", $"{token}-sku-1"));
            var itemIds = new List<long> { item1 };
            if (mixed)
            {
                itemIds.Add(Scalar(
                    "INSERT INTO items(name, barcode) VALUES (@name, @barcode) RETURNING id;",
                    ("name", $"{token}-item-2"),
                    ("barcode", $"{token}-sku-2")));
            }

            var locationId = Scalar(
                "INSERT INTO locations(code, name) VALUES (@code, @name) RETURNING id;",
                ("code", $"{token}-loc"),
                ("name", $"{token}-location"));
            var targetPartnerId = Scalar(
                "INSERT INTO partners(name, code, created_at) VALUES (@name, @code, @created) RETURNING id;",
                ("name", $"{token}-partner"),
                ("code", $"{token}-partner"),
                ("created", "2042-01-01T00:00:00"));
            var sourceOrderId = Scalar(
                "INSERT INTO orders(order_ref, order_type, status, created_at) VALUES (@ref, 'INTERNAL', 'IN_PROGRESS', @created) RETURNING id;",
                ("ref", $"{token}-source"),
                ("created", "2042-01-01T00:00:00"));
            var targetOrderId = Scalar(
                "INSERT INTO orders(order_ref, order_type, partner_id, status, created_at) VALUES (@ref, 'CUSTOMER', @partner_id, 'IN_PROGRESS', @created) RETURNING id;",
                ("ref", $"{token}-target"),
                ("partner_id", targetPartnerId),
                ("created", "2042-01-01T00:00:00"));

            var sourceLineIds = new List<long>();
            var targetLineIds = new Dictionary<long, long>();
            for (var index = 0; index < itemIds.Count; index++)
            {
                var qty = mixed ? (index == 0 ? 60d : 40d) : 100d;
                var itemId = itemIds[index];
                sourceLineIds.Add(Scalar(
                    @"INSERT INTO order_lines(
    order_id, item_id, qty_ordered, production_purpose, production_pallet_group)
VALUES(@order_id, @item_id, @qty, 'INTERNAL_STOCK', 'MIX-1')
RETURNING id;",
                    ("order_id", sourceOrderId),
                    ("item_id", itemId),
                    ("qty", qty)));
                targetLineIds[itemId] = Scalar(
                    @"INSERT INTO order_lines(
    order_id, item_id, qty_ordered, production_purpose)
VALUES(@order_id, @item_id, @qty, 'CUSTOMER_ORDER')
RETURNING id;",
                    ("order_id", targetOrderId),
                    ("item_id", itemId),
                    ("qty", qty));
            }

            var sourcePrdDocId = Scalar(
                @"INSERT INTO docs(doc_ref, type, status, created_at, order_id, order_ref)
VALUES(@ref, 'PRODUCTION_RECEIPT', 'DRAFT', @created, @order_id, @order_ref)
RETURNING id;",
                ("ref", $"{token}-source-prd"),
                ("created", "2042-01-01T00:00:00"),
                ("order_id", sourceOrderId),
                ("order_ref", $"{token}-source"));
            var targetPrdDocId = Scalar(
                @"INSERT INTO docs(doc_ref, type, status, created_at, order_id, order_ref)
VALUES(@ref, 'PRODUCTION_RECEIPT', 'DRAFT', @created, @order_id, @order_ref)
RETURNING id;",
                ("ref", $"{token}-target-prd"),
                ("created", "2042-01-01T00:00:00"),
                ("order_id", targetOrderId),
                ("order_ref", $"{token}-target"));

            var sourceDocLineIds = new List<long>();
            for (var index = 0; index < itemIds.Count; index++)
            {
                var qty = mixed ? (index == 0 ? 60d : 40d) : 100d;
                sourceDocLineIds.Add(Scalar(
                    @"INSERT INTO doc_lines(
    doc_id, order_line_id, production_purpose, item_id, qty, to_location_id, to_hu)
VALUES(@doc_id, @order_line_id, 'INTERNAL_STOCK', @item_id, @qty, @location_id, @hu)
RETURNING id;",
                    ("doc_id", sourcePrdDocId),
                    ("order_line_id", sourceLineIds[index]),
                    ("item_id", itemIds[index]),
                    ("qty", qty),
                    ("location_id", locationId),
                    ("hu", huCode)));
            }

            var productionPalletId = Scalar(
                @"INSERT INTO production_pallets(
    prd_doc_id, doc_line_id, order_id, order_line_id, item_id, hu_code,
    planned_qty, to_location_id, status, created_at)
VALUES(
    @prd_doc_id, @doc_line_id, @order_id, @order_line_id, @item_id, @hu,
    @planned_qty, @location_id, 'PLANNED', @created_at)
RETURNING id;",
                ("prd_doc_id", sourcePrdDocId),
                ("doc_line_id", sourceDocLineIds[0]),
                ("order_id", sourceOrderId),
                ("order_line_id", sourceLineIds[0]),
                ("item_id", itemIds[0]),
                ("hu", huCode),
                ("planned_qty", 100d),
                ("location_id", locationId),
                ("created_at", "2042-01-01T00:00:00"));

            for (var index = 0; index < itemIds.Count; index++)
            {
                var qty = mixed ? (index == 0 ? 60d : 40d) : 100d;
                Scalar(
                    @"INSERT INTO production_pallet_lines(
    production_pallet_id, doc_line_id, order_line_id, item_id,
    planned_qty, filled_qty, created_at)
VALUES(
    @production_pallet_id, @doc_line_id, @order_line_id, @item_id,
    @planned_qty, 0, @created_at)
RETURNING id;",
                    ("production_pallet_id", productionPalletId),
                    ("doc_line_id", sourceDocLineIds[index]),
                    ("order_line_id", sourceLineIds[index]),
                    ("item_id", itemIds[index]),
                    ("planned_qty", qty),
                    ("created_at", "2042-01-01T00:00:00"));
            }

            return new AdoptionFixture(
                connectionString,
                token,
                sourceOrderId,
                targetOrderId,
                sourceLineIds.ToArray(),
                targetLineIds,
                sourcePrdDocId,
                targetPrdDocId,
                productionPalletId,
                locationId,
                targetPartnerId,
                itemIds.ToArray(),
                sourceDocLineIds.ToArray(),
                huCode);
        }

        public ProductionPalletSelectedAdoption BuildSelectedAdoption(
            string expectedStatus = ProductionPalletStatus.Planned, long? palletId = null, string? huCode = null)
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            var lines = new List<ProductionPalletSelectedAdoptionLine>();
            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT pll.doc_line_id, pll.order_line_id, pll.item_id, pll.planned_qty
FROM production_pallet_lines pll
WHERE pll.production_pallet_id = @pallet_id
ORDER BY pll.id;";
            command.Parameters.AddWithValue("pallet_id", palletId ?? ProductionPalletId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var itemId = reader.GetInt64(2);
                lines.Add(new ProductionPalletSelectedAdoptionLine
                {
                    DocLineId = reader.GetInt64(0),
                    SourceOrderLineId = reader.GetInt64(1),
                    TargetOrderLineId = TargetOrderLineIdsByItemId[itemId],
                    ItemId = itemId,
                    PlannedQty = reader.GetDouble(3)
                });
            }

            return new ProductionPalletSelectedAdoption
            {
                ProductionPalletId = palletId ?? ProductionPalletId,
                SourceOrderId = SourceOrderId,
                SourcePrdDocId = SourcePrdDocId,
                ExpectedStatus = expectedStatus,
                HuCode = huCode ?? HuCode,
                TargetOrderLineId = TargetOrderLineIdsByItemId[_itemIds[0]],
                Lines = lines
            };
        }

        public void SeedTargetReservation(long targetLineId, long itemId, double qty, string huCode)
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
INSERT INTO order_receipt_plan_lines(
    order_id, order_line_id, item_id, qty_planned, to_location_id, to_hu, sort_order)
VALUES(@order_id, @order_line_id, @item_id, @qty, @location_id, @hu, 0);";
            command.Parameters.AddWithValue("order_id", TargetOrderId);
            command.Parameters.AddWithValue("order_line_id", targetLineId);
            command.Parameters.AddWithValue("item_id", itemId);
            command.Parameters.AddWithValue("qty", qty);
            command.Parameters.AddWithValue("location_id", _locationId);
            command.Parameters.AddWithValue("hu", huCode);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        public void AddUnexpectedLedgerForTargetHu()
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();

            long itemId;
            using (var itemCommand = connection.CreateCommand())
            {
                itemCommand.CommandText =
                    "INSERT INTO items(name, barcode) VALUES (@name, @barcode) RETURNING id;";
                itemCommand.Parameters.AddWithValue("name", $"{Token}-unexpected-ledger-item");
                itemCommand.Parameters.AddWithValue("barcode", $"{Token}-unexpected-ledger-sku");
                itemId = Convert.ToInt64(itemCommand.ExecuteScalar());
                _extraItemIds.Add(itemId);
            }

            using var ledgerCommand = connection.CreateCommand();
            ledgerCommand.CommandText = @"
INSERT INTO ledger(ts, doc_id, item_id, location_id, qty_delta, hu_code, hu)
VALUES(@timestamp, @doc_id, @item_id, @location_id, 1, @hu, @hu);";
            ledgerCommand.Parameters.AddWithValue("doc_id", TargetPrdDocId);
            ledgerCommand.Parameters.AddWithValue("item_id", itemId);
            ledgerCommand.Parameters.AddWithValue("location_id", _locationId);
            ledgerCommand.Parameters.AddWithValue("hu", HuCode);
            ledgerCommand.Parameters.AddWithValue("timestamp", "2042-01-02T00:00:00");
            Assert.Equal(1, ledgerCommand.ExecuteNonQuery());
        }

        public (long Id, string Hu) AddSecondSourcePallet()
        {
            var hu = $"{Token}-second-HU";
            return (AddFixturePallet(SourceOrderId, SourcePrdDocId, SourceOrderLineIds.Single(), 100, hu, filled: false), hu);
        }

        public long CompleteAdoptedInDedicatedReceipt(PostgresDataStore store)
        {
            long docId = 0;
            store.ExecuteInTransaction(tx =>
            {
                var now = DateTime.UtcNow;
                docId = tx.AddDoc(new Doc
                {
                    DocRef = $"{Token}-dedicated-prd", Type = DocType.ProductionReceipt,
                    Status = DocStatus.Draft, OrderId = TargetOrderId, OrderRef = $"{Token}-target", CreatedAt = now
                });
                tx.AssignProductionPalletToPrdDoc(ProductionPalletId, docId);
                tx.MarkProductionPalletFilled(ProductionPalletId, now, null);
                foreach (var line in tx.GetDocLines(docId))
                {
                    tx.AddLedgerEntry(new LedgerEntry
                    {
                        DocId = docId, Timestamp = now, ItemId = line.ItemId, LocationId = _locationId,
                        QtyDelta = line.Qty, HuCode = HuCode
                    });
                }
                tx.UpdateDocStatus(docId, DocStatus.Closed, now);
            });
            return docId;
        }

        public (long DocId, string Hu) CompleteOrdinaryTargetPallet(PostgresDataStore store)
        {
            var hu = $"{Token}-own-filled-HU";
            var docId = store.AddDoc(new Doc
            {
                DocRef = $"{Token}-own-filled-prd", Type = DocType.ProductionReceipt, Status = DocStatus.Draft,
                OrderId = TargetOrderId, OrderRef = $"{Token}-target", CreatedAt = DateTime.UtcNow
            });
            AddFixturePallet(TargetOrderId, docId, TargetOrderLineIdsByItemId[_itemIds[0]], 100, hu, filled: true);
            return (docId, hu);
        }

        public (long OrderId, long LineId) AddRebindingCustomer(PostgresDataStore store, long itemId)
        {
            var orderId = store.AddOrder(new Order
            {
                OrderRef = $"{Token}-next", Type = OrderType.Customer, PartnerId = _targetPartnerId,
                Status = OrderStatus.InProgress, CreatedAt = DateTime.UtcNow
            });
            _extraOrderIds.Add(orderId);
            var lineId = store.AddOrderLine(new OrderLine
            {
                OrderId = orderId, ItemId = itemId, QtyOrdered = 100,
                ProductionPurpose = ProductionLinePurpose.CustomerOrder
            });
            return (orderId, lineId);
        }

        public long AddOrdinaryTargetPallet()
        {
            return AddFixturePallet(TargetOrderId, TargetPrdDocId,
                TargetOrderLineIdsByItemId[_itemIds[0]], 10, $"{Token}-own-HU", filled: false);
        }

        public string CompleteSourceRemainder(double qty)
        {
            var hu = $"{Token}-completed-HU";
            AddFixturePallet(SourceOrderId, SourcePrdDocId, SourceOrderLineIds.Single(), qty, hu, filled: true);
            return hu;
        }

        private long AddFixturePallet(long orderId, long docId, long orderLineId, double qty, string hu, bool filled)
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
WITH line AS (
 INSERT INTO doc_lines(doc_id, order_line_id, production_purpose, item_id, qty, to_location_id, to_hu)
 VALUES(@doc_id, @order_line_id, @purpose, @item_id, @qty, @location_id, @hu)
 RETURNING id
), pallet AS (
 INSERT INTO production_pallets(prd_doc_id, doc_line_id, order_id, order_line_id, item_id, hu_code,
 planned_qty, to_location_id, status, created_at, filled_at)
 SELECT @doc_id, id, @order_id, @order_line_id, @item_id, @hu, @qty, @location_id,
 @status, '2042-01-02T00:00:00', CASE WHEN @filled THEN '2042-01-02T00:00:00' ELSE NULL END FROM line
 RETURNING id, doc_line_id
), component AS (
 INSERT INTO production_pallet_lines(production_pallet_id, doc_line_id, order_line_id, item_id,
 planned_qty, filled_qty, created_at, filled_at)
 SELECT id, doc_line_id, @order_line_id, @item_id, @qty, CASE WHEN @filled THEN @qty ELSE 0 END,
 '2042-01-02T00:00:00', CASE WHEN @filled THEN '2042-01-02T00:00:00' ELSE NULL END FROM pallet
 RETURNING id
) SELECT id FROM pallet;";
            command.Parameters.AddWithValue("doc_id", docId);
            command.Parameters.AddWithValue("order_line_id", orderLineId);
            command.Parameters.AddWithValue("order_id", orderId);
            command.Parameters.AddWithValue("item_id", _itemIds[0]);
            command.Parameters.AddWithValue("qty", qty);
            command.Parameters.AddWithValue("location_id", _locationId);
            command.Parameters.AddWithValue("hu", hu);
            command.Parameters.AddWithValue("status", filled ? "FILLED" : "PLANNED");
            command.Parameters.AddWithValue("purpose", orderId == SourceOrderId ? "INTERNAL_STOCK" : "CUSTOMER_ORDER");
            command.Parameters.AddWithValue("filled", filled);
            var id = Convert.ToInt64(command.ExecuteScalar());
            if (filled)
            {
                command.CommandText = @"
INSERT INTO ledger(ts, doc_id, item_id, location_id, qty_delta, hu_code, hu)
VALUES('2042-01-02T00:00:00', @doc_id, @item_id, @location_id, @qty, @hu, @hu);
UPDATE docs SET status='CLOSED', closed_at='2042-01-02T00:00:00' WHERE id=@doc_id;";
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            return id;
        }

        public string ReadRawSourceStatus()
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT status FROM orders WHERE id=@id";
            command.Parameters.AddWithValue("id", SourceOrderId);
            return (string)command.ExecuteScalar()!;
        }

        public void SetSingleSourceQty(double qty)
        {
            Assert.Single(SourceOrderLineIds);
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE order_lines SET qty_ordered = @qty WHERE id = @line_id;";
            command.Parameters.AddWithValue("qty", qty);
            command.Parameters.AddWithValue("line_id", SourceOrderLineIds.Single());
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        public void DeleteSourcePrdDoc()
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM docs WHERE id = @doc_id;";
            command.Parameters.AddWithValue("doc_id", SourcePrdDocId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        public void SetPalletPrinted(DateTime printedAt)
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
UPDATE production_pallets
SET status = 'PRINTED',
    printed_at = @printed_at
WHERE id = @pallet_id;";
            command.Parameters.AddWithValue("printed_at", printedAt.ToString("O"));
            command.Parameters.AddWithValue("pallet_id", ProductionPalletId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        public void SetCurrentPalletStatus(string status)
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE production_pallets SET status = @status WHERE id = @pallet_id;";
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("pallet_id", ProductionPalletId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        public void ConsumeSourceDemandAndDeleteOperationalSourceRows()
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var transaction = connection.BeginTransaction();

            using (var deleteLines = connection.CreateCommand())
            {
                deleteLines.Transaction = transaction;
                deleteLines.CommandText = "DELETE FROM order_lines WHERE id = ANY(@ids);";
                deleteLines.Parameters.AddWithValue("ids", SourceOrderLineIds);
                deleteLines.ExecuteNonQuery();
            }

            using (var deleteDoc = connection.CreateCommand())
            {
                deleteDoc.Transaction = transaction;
                deleteDoc.CommandText = "DELETE FROM docs WHERE id = @doc_id;";
                deleteDoc.Parameters.AddWithValue("doc_id", SourcePrdDocId);
                Assert.Equal(1, deleteDoc.ExecuteNonQuery());
            }

            using (var mergeSource = connection.CreateCommand())
            {
                mergeSource.Transaction = transaction;
                mergeSource.CommandText = "UPDATE orders SET status = 'MERGED' WHERE id = @order_id;";
                mergeSource.Parameters.AddWithValue("order_id", SourceOrderId);
                Assert.Equal(1, mergeSource.ExecuteNonQuery());
            }

            transaction.Commit();
        }

        public int CountLedgerRowsForHu()
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT COUNT(*)
FROM ledger
WHERE UPPER(BTRIM(COALESCE(hu_code, hu, ''))) = UPPER(BTRIM(@hu));";
            command.Parameters.AddWithValue("hu", HuCode);
            return Convert.ToInt32(command.ExecuteScalar());
        }

        public void DeleteSourceOrderLines()
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM order_lines WHERE id = ANY(@ids);";
            command.Parameters.AddWithValue("ids", SourceOrderLineIds);
            command.ExecuteNonQuery();
        }

        public (long? OrderId, long PrdDocId, long? OrderLineId) ReadPalletOwnership()
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT order_id, prd_doc_id, order_line_id
FROM production_pallets
WHERE id = @id;";
            command.Parameters.AddWithValue("id", ProductionPalletId);
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            return (
                reader.IsDBNull(0) ? null : reader.GetInt64(0),
                reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2));
        }

        public void Dispose()
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
DELETE FROM order_coverage_transfers
WHERE source_order_id = @source_order_id OR target_order_id = @target_order_id;

DELETE FROM order_receipt_plan_lines
WHERE order_id = ANY(@order_ids);

DELETE FROM ledger
WHERE UPPER(BTRIM(COALESCE(hu_code, hu, ''))) = UPPER(BTRIM(@hu))
   OR doc_id IN (SELECT id FROM docs WHERE order_id = ANY(@order_ids));

DELETE FROM production_pallet_lines
WHERE production_pallet_id IN (SELECT id FROM production_pallets WHERE order_id = ANY(@order_ids) OR id = @pallet_id);

DELETE FROM production_pallets
WHERE order_id = ANY(@order_ids) OR id = @pallet_id;

DELETE FROM doc_lines
WHERE doc_id IN (
    SELECT id FROM docs WHERE order_id = ANY(@order_ids)
);

DELETE FROM docs
WHERE order_id = ANY(@order_ids);

DELETE FROM order_lines
WHERE order_id = ANY(@order_ids);

DELETE FROM orders
WHERE id = ANY(@order_ids);

DELETE FROM partners
WHERE id = @partner_id;

DELETE FROM locations
WHERE id = @location_id;

DELETE FROM items
WHERE id = ANY(@item_ids);";
            command.Parameters.AddWithValue("source_order_id", SourceOrderId);
            command.Parameters.AddWithValue("target_order_id", TargetOrderId);
            command.Parameters.AddWithValue("pallet_id", ProductionPalletId);
            command.Parameters.AddWithValue("doc_line_ids", _sourceDocLineIds);
            command.Parameters.AddWithValue("doc_ids", new[] { SourcePrdDocId, TargetPrdDocId });
            command.Parameters.AddWithValue("order_ids", new[] { SourceOrderId, TargetOrderId }.Concat(_extraOrderIds).ToArray());
            command.Parameters.AddWithValue("partner_id", _targetPartnerId);
            command.Parameters.AddWithValue("location_id", _locationId);
            command.Parameters.AddWithValue("hu", HuCode);
            command.Parameters.AddWithValue("item_ids", _itemIds.Concat(_extraItemIds).ToArray());
            command.ExecuteNonQuery();
        }
    }
}
