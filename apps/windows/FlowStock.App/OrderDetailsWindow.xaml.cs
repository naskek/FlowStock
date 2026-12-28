using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using FlowStock.Core.Models;
using FlowStock.Core.Services;
using Microsoft.Win32;

namespace FlowStock.App;

public partial class OrderDetailsWindow : Window
{
    private const double QtyTolerance = 0.000001;
    private readonly AppServices _services;
    private readonly ObservableCollection<Partner> _partners = new();
    private readonly List<Partner> _partnersAll = new();
    private readonly ObservableCollection<OrderLineView> _lines = new();
    // Server preview of new, unsaved automatic prices. Never used as write intent.
    private readonly Dictionary<OrderLineView, decimal> _automaticPricePreviews = new();
    private bool _orderLinesLoaded = true;
    private bool _commercialShipmentMetricsAvailable = true;
    private readonly bool _isUiPreview;
    private readonly HashSet<long> _customPalletCapacityLineIds = new();
    private readonly List<OrderTypeOption> _typeOptions = new()
    {
        new OrderTypeOption(OrderType.Customer, "Клиентский заказ"),
        new OrderTypeOption(OrderType.Internal, "Внутренний заказ на выпуск")
    };

    private Order? _order;
    private OrderLineView? _selectedLine;
    private long? _orderId;
    private bool _isLoading;
    private bool _hasUnsavedChanges;
    private bool _saveInProgress;
    private bool _allowCloseWithoutPrompt;
    private bool _suppressPartnerFilter;
    private bool _productionPalletHuLocked;
    private bool _isQtyPersistInProgress;
    private bool _liveRefreshPending;
    private bool _liveRefreshInProgress;
    private bool _hasCompletedInitialLoad;
    private bool _isClosed;
    private bool _isOrderLinesGridSorting;
    private bool _suppressOrderLineSelectionChanged;
    private bool _suppressPartialOutboundPermissionChange;
    private bool _partialOutboundPermissionInFlight;
    private bool _canonicalPartialOutboundPermission;
    private OrderStatus _canonicalPartialOutboundStatus = OrderStatus.Draft;
    private bool _canonicalPartialOutboundIsCustomer = true;
    private long _orderLineSelectionRestoreGeneration;
    private long _orderLinesGridColumnWidthRestoreGeneration;
    private long _orderLinesGridSortingGeneration;
    private readonly IDisposable _liveRefreshSubscription;
    private WpfSelectedCoveragePlanRequest? _pendingSelectedCoveragePlanRequest;
    private readonly CustomerOrderHuBindingCoordinator _huBinding;

    public event EventHandler? OrderStateChanged;

    public OrderDetailsWindow(AppServices services)
    {
        _services = services;
        _huBinding = new CustomerOrderHuBindingCoordinator(
            services.WpfReadApi,
            orderId => services.DataStore.GetOrderReceiptPlanLines(orderId));
        InitializeComponent();
        InitializeData();
        _liveRefreshSubscription = RegisterLiveRefresh();
        Title = "Новый заказ";
        ((UIElement)Content).IsEnabled = false;
        SaveStatusText.Text = "Загрузка заказа…";
        Loaded += InitializeNewOrderAsync;
    }

    public OrderDetailsWindow(AppServices services, long orderId)
    {
        _services = services;
        _huBinding = new CustomerOrderHuBindingCoordinator(
            services.WpfReadApi,
            id => services.DataStore.GetOrderReceiptPlanLines(id));
        _orderId = orderId;
        InitializeComponent();
        InitializeData();
        _liveRefreshSubscription = RegisterLiveRefresh();
        LoadPartners();
        LoadOrder();
    }

    private IDisposable RegisterLiveRefresh()
    {
        Activated += (_, _) => ApplyPendingLiveRefresh();
        Closed += (_, _) =>
        {
            _isClosed = true;
            _liveRefreshPending = false;
            _liveRefreshSubscription.Dispose();
            _huBinding.Dispose();
        };
        return _services.LiveRefresh.Register(
            CanApplyLiveRefresh,
            ApplyLiveRefresh,
            () =>
            {
                if (!_isClosed)
                {
                    _liveRefreshPending = true;
                }
            });
    }

    private bool CanApplyLiveRefresh()
    {
        return _orderId.HasValue
               && !_isClosed
               && _hasCompletedInitialLoad
               && IsVisible
               && IsActive
               && !_isLoading
               && !_hasUnsavedChanges
               && !_saveInProgress
               && !_isQtyPersistInProgress
               && !_liveRefreshInProgress
               && !IsOrderLinesGridInteracting();
    }

    private bool IsOrderLinesGridInteracting()
    {
        return OrderLinesGrid.IsKeyboardFocusWithin
               || OrderLinesGrid.IsMouseOver
               || _isOrderLinesGridSorting
               || _suppressOrderLineSelectionChanged
               || WpfLiveRefreshGuard.IsDataGridEditing(OrderLinesGrid)
               || CaptureSelectedOrderLineId().HasValue;
    }

    private void ApplyLiveRefresh()
    {
        if (_isClosed)
        {
            return;
        }

        if (!CanApplyLiveRefresh())
        {
            _liveRefreshPending = true;
            return;
        }

        _liveRefreshPending = false;
        _liveRefreshInProgress = true;
        try
        {
            LoadOrder(CaptureSelectedOrderLineId());
        }
        finally
        {
            _liveRefreshInProgress = false;
        }
    }

    private void ApplyPendingLiveRefresh()
    {
        if (!_isClosed && _liveRefreshPending)
        {
            ApplyLiveRefresh();
        }
    }

    private void InitializeData()
    {
        OrderLinesGrid.ItemsSource = _huBinding.Lines;
        OrderLinesGrid.CellEditEnding += (_, _) => Dispatcher.BeginInvoke(ApplyPendingLiveRefresh);
        OrderLinesGrid.MouseLeave += (_, _) => Dispatcher.BeginInvoke(ApplyPendingLiveRefresh);
        OrderLinesGrid.LostKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(ApplyPendingLiveRefresh);
        OrderLinesGrid.Sorting += OrderLinesGrid_Sorting;
        PartnerCombo.ItemsSource = _partners;
        TypeCombo.ItemsSource = _typeOptions;

        OrderRefBox.TextChanged += OrderHeaderChanged;
        TypeCombo.SelectionChanged += TypeCombo_SelectionChanged;
        PartnerCombo.SelectionChanged += OrderHeaderChanged;
        PartnerCombo.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler(PartnerCombo_TextChanged));
        DueDatePicker.SelectedDateChanged += OrderHeaderChanged;
        CommentBox.TextChanged += OrderHeaderChanged;
    }

    private void OrderDetailsWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!DeleteKeyGesture.IsDeleteGesture(e)
            || !OrderLinesGrid.IsKeyboardFocusWithin
            || !CanDeleteSelectedOrderLine())
        {
            return;
        }

        e.Handled = true;
        DeleteLine_Click(OrderLinesGrid, new RoutedEventArgs());
    }

    private void LoadPartners()
    {
        _partnersAll.Clear();
        _partners.Clear();
        if (_services.WpfPartnerApi.TryGetPartners(out var apiPartners))
        {
            foreach (var entry in apiPartners)
            {
                if (entry.Status == PartnerStatus.Supplier)
                {
                    continue;
                }

                _partnersAll.Add(entry.Partner);
            }
            ApplyPartnerFilter();
            return;
        }

        var partners = _services.WpfReadApi.TryGetPartners(out var readApiPartners)
            ? readApiPartners
            : Array.Empty<Partner>();
        foreach (var partner in partners)
        {
            _partnersAll.Add(partner);
        }

        ApplyPartnerFilter();
    }

    private void ApplyPartnerFilter(string? query = null, long? forceIncludePartnerId = null)
    {
        var normalized = NormalizePartnerSearch(query);
        var selectedPartnerId = forceIncludePartnerId ?? (PartnerCombo.SelectedItem as Partner)?.Id;

        _suppressPartnerFilter = true;
        try
        {
            _partners.Clear();
            foreach (var partner in _partnersAll)
            {
                if (selectedPartnerId.HasValue && partner.Id == selectedPartnerId.Value
                    || PartnerMatchesSearch(partner, normalized))
                {
                    _partners.Add(partner);
                }
            }
        }
        finally
        {
            _suppressPartnerFilter = false;
        }
    }

    private void PartnerCombo_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoading || _suppressPartnerFilter || !PartnerCombo.IsKeyboardFocusWithin)
        {
            return;
        }

        var text = PartnerCombo.Text ?? string.Empty;
        ApplyPartnerFilter(text);
        PartnerCombo.IsDropDownOpen = !string.IsNullOrWhiteSpace(text) && _partners.Count > 0;
        RestoreComboText(PartnerCombo, text);
    }

    private async void InitializeNewOrderAsync(object sender, RoutedEventArgs e)
    {
        Loaded -= InitializeNewOrderAsync;
        var elapsed = Stopwatch.StartNew();
        try
        {
            // The synchronous read clients run off the dispatcher. Only plain
            // reference data crosses back to the UI; no controls leave this thread.
            var references = await Task.Run(() =>
            {
                var stage = Stopwatch.StartNew();
                var partnersOk = _services.WpfPartnerApi.TryGetPartners(out var partners);
                _services.AppLogger.Info($"new_order_load partners_ms={stage.ElapsedMilliseconds} ok={partnersOk}");
                stage.Restart();
                var refOk = _services.WpfReadApi.TryGenerateNextOrderRef(out var orderRef);
                _services.AppLogger.Info($"new_order_load next_ref_ms={stage.ElapsedMilliseconds} ok={refOk}");
                if (!partnersOk || !refOk)
                    throw new InvalidOperationException("Не удалось загрузить новый заказ. Откройте «Новый заказ» повторно.");
                return (Partners: partners, OrderRef: orderRef);
            });
            if (_isClosed) return;
            _partnersAll.Clear();
            _partnersAll.AddRange(references.Partners
                .Where(entry => entry.Status != PartnerStatus.Supplier).Select(entry => entry.Partner));
            ApplyPartnerFilter();
            PrepareNewOrder(references.OrderRef);
            ((UIElement)Content).IsEnabled = true;
        }
        catch (Exception ex)
        {
            _services.AppLogger.Error("New order initialization failed", ex);
            if (_isClosed) return;
            MessageBox.Show(ex.Message, "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
            Close();
        }
        finally
        {
            _services.AppLogger.Info($"new_order_load completed_ms={elapsed.ElapsedMilliseconds} closed={_isClosed}");
        }
    }

    private void PrepareNewOrder(string orderRef)
    {
        BeginLoad();
        Title = "Новый заказ";
        _order = null;
        _orderId = null;
        OrderRefBox.Text = orderRef;
        TypeCombo.SelectedItem = _typeOptions.First(option => option.Type == OrderType.Customer);
        PartnerCombo.SelectedItem = null;
        DueDatePicker.SelectedDate = null;
        CommentBox.Text = string.Empty;
        _canonicalPartialOutboundPermission = false;
        _canonicalPartialOutboundStatus = OrderStatus.Draft;
        _canonicalPartialOutboundIsCustomer = true;
        ApplyPartialOutboundPermissionState();
        SetOrderStatusPresentation(
            OrderStatusMapper.StatusToString(OrderStatus.Draft),
            OrderStatusMapper.StatusToDisplayName(OrderStatus.Draft, OrderType.Customer));
        _lines.Clear();
        _automaticPricePreviews.Clear();
        _orderLinesLoaded = true;
        _commercialShipmentMetricsAvailable = true;
        _customPalletCapacityLineIds.Clear();
        _productionPalletHuLocked = false;
        _huBinding.ResetForNewOrder();
        UpdateTypeUi();
        RefreshLineMetrics();
        SetEditingEnabled(true);
        UpdateMarkingExportButton();
        UpdatePalletButtons();
        SaveStatusText.Text = string.Empty;
        EndLoad();
    }

    private void ReloadCanonicalOrderStateAfterPersist(long? reselectLineId = null)
    {
        if (!_orderId.HasValue)
        {
            return;
        }

        LoadOrder(reselectLineId);
    }

    private void LoadOrder(long? reselectLineId = null)
    {
        if (!_orderId.HasValue)
        {
            return;
        }

        var selectedLineId = reselectLineId ?? CaptureSelectedOrderLineId();
        var columnWidths = CaptureOrderLinesGridColumnWidths();
        BeginLoad();
        _huBinding.BeginLoad();
        _order = _services.WpfReadApi.TryGetOrder(_orderId.Value, out var apiOrder)
            ? apiOrder
            : null;
        if (_order == null)
        {
            MessageBox.Show("Заказ не найден.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Information);
            EndLoad();
            Close();
            return;
        }

        Title = $"Заказ: {_order.OrderRef}";
        OrderRefBox.Text = _order.OrderRef;
        TypeCombo.SelectedItem = _typeOptions.FirstOrDefault(option => option.Type == _order.Type)
                                ?? _typeOptions.First();
        PartnerCombo.SelectedItem = _order.PartnerId.HasValue
            ? _partnersAll.FirstOrDefault(p => p.Id == _order.PartnerId.Value)
            : null;
        DueDatePicker.SelectedDate = _order.DueDate;
        CommentBox.Text = _order.Comment ?? string.Empty;
        _canonicalPartialOutboundPermission = _order.EffectiveAllowPartialOutbound;
        _canonicalPartialOutboundStatus = _order.Status;
        _canonicalPartialOutboundIsCustomer = _order.Type == OrderType.Customer;
        ApplyPartialOutboundPermissionState();

        var isFinalStatus = _order.Status is OrderStatus.Shipped or OrderStatus.Cancelled or OrderStatus.Merged;
        SetOrderStatusPresentation(_order.OperatorStatusPresentation);

        _lines.Clear();
        _automaticPricePreviews.Clear();
        _orderLinesLoaded = _services.WpfReadApi.TryGetOrderLines(_order.Id, out var apiLines);
        _commercialShipmentMetricsAvailable = _orderLinesLoaded;
        var lines = _orderLinesLoaded ? apiLines : Array.Empty<OrderLineView>();
        foreach (var line in lines)
        {
            line.MixedPalletGroupNumber = ProductionPalletGroupHelper.ParseNumber(line.ProductionPalletGroup);
            if (_customPalletCapacityLineIds.Contains(line.Id) && line.CanUseCustomPalletCapacity)
            {
                line.UseCustomPalletCapacity = true;
            }
            else if (!line.CanUseCustomPalletCapacity)
            {
                _customPalletCapacityLineIds.Remove(line.Id);
            }
            _lines.Add(line);
        }
        _productionPalletHuLocked = HasPrintedOrFilledProductionPallets(_order.Id);

        SaveStatusText.Text = string.Empty;
        UpdateTypeUi();
        RefreshLineMetrics();
        SetEditingEnabled(!isFinalStatus);
        UpdateMarkingExportButton();
        UpdatePalletButtons();
        SyncHuBindingLines();
        _huBinding.EndLoad();
        ApplyProductionHuCodesFromStore(_order.Id);
        ForceOrderLinesGridRefresh();
        EndLoad();
        RestoreSelectedOrderLineByIdDeferred(selectedLineId);
        RestoreOrderLinesGridColumnWidthsDeferred(columnWidths);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saveInProgress || !TryGetHeaderValues(false, out var orderRef, out var type, out var partnerId, out var dueDate, out var comment))
            return;

        _saveInProgress = true;
        var content = (UIElement)Content;
        content.IsEnabled = false;
        SaveStatusText.Text = "Сохранение…";
        try
        {
            bool saved;
            if (_orderId.HasValue)
            {
                var result = await _services.WpfUpdateOrders.UpdateOrderAsync(new WpfUpdateOrderContext(
                    _orderId.Value, orderRef, type, partnerId, dueDate, OrderStatus.InProgress,
                    comment, _lines.ToList(), false));
                saved = ApplyUpdateOrderResult(result, showFeedback: false, reloadAfterPersist: false);
            }
            else
            {
                saved = TryCreateOrderViaServer(orderRef, type, partnerId, dueDate, comment, showFeedback: false);
            }

            if (saved)
            {
                _allowCloseWithoutPrompt = true;
                Close();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Заказы", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _saveInProgress = false;
            content.IsEnabled = true;
            SaveStatusText.Text = string.Empty;
        }
    }

    private async void ExportMarking_Click(object sender, RoutedEventArgs e)
    {
        if (!HasMarkableLines())
        {
            MessageBox.Show("В заказе нет маркируемых строк с GTIN.", "Маркировка", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!_orderId.HasValue || _hasUnsavedChanges)
        {
            MessageBox.Show("Сначала сохраните заказ. Excel формируется по сохранённым данным.", "Excel ЧЗ");
            return;
        }

        ExportMarkingButton.IsEnabled = false;
        try
        {
            var preview = await _services.WpfMarkingApi.TryPreviewOrderAsync(_orderId.Value).ConfigureAwait(true);
            if (!preview.IsSuccess)
            {
                MessageBox.Show(preview.Message, "Маркировка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (preview.LineCount == 0 && preview.TotalQty <= 0)
            {
                MessageBox.Show(preview.Message, "Маркировка", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var previewDialog = new OrderMarkingExportPreviewWindow(preview)
            {
                Owner = this
            };
            if (previewDialog.ShowDialog() != true)
            {
                return;
            }

            var result = await _services.WpfMarkingApi.TryExportOrderAsync(_orderId.Value, selectedLineIds: previewDialog.SelectedLineIds, snapshot: preview.Snapshot).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                MessageBox.Show(result.Message, "Маркировка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (result.FileBytes != null)
            {
                var dialog = new SaveFileDialog
                {
                    Title = "Сохранить Excel ЧЗ",
                    Filter = "Excel (*.xlsx)|*.xlsx",
                    FileName = string.IsNullOrWhiteSpace(result.FileName)
                        ? $"chestny_znak_order_{_orderId.Value}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
                        : result.FileName
                };
                if (dialog.ShowDialog(this) == true)
                {
                    try { File.WriteAllBytes(dialog.FileName, result.FileBytes); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        MessageBox.Show("Не удалось сохранить файл. Данные не изменены; можно повторить формирование.\n" + ex.Message,
                            "Excel ЧЗ", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                }
                else
                {
                    MessageBox.Show(
                        "Формирование Excel ЧЗ на сервере завершено, но локальный файл не сохранён. "
                        + "Данные не изменены. Можно сформировать файл повторно.",
                        "Маркировка",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    LoadOrder();
                    OrderStateChanged?.Invoke(this, EventArgs.Empty);
                    return;
                }
            }

            MessageBox.Show(result.Message, "Маркировка", MessageBoxButton.OK, MessageBoxImage.Information);
            LoadOrder();
            OrderStateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            UpdateMarkingExportButton();
        }
    }

    private void CustomPalletCapacityLineCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox checkBox
            || !TryGetLineFromGridContext(checkBox.DataContext, out var line))
        {
            return;
        }

        if (!line.CanUseCustomPalletCapacity)
        {
            line.UseCustomPalletCapacity = false;
            checkBox.IsChecked = false;
            _customPalletCapacityLineIds.Remove(line.Id);
            return;
        }

        line.UseCustomPalletCapacity = checkBox.IsChecked == true;
        if (line.UseCustomPalletCapacity)
        {
            _customPalletCapacityLineIds.Add(line.Id);
        }
        else
        {
            _customPalletCapacityLineIds.Remove(line.Id);
        }
    }

    private bool TryPromptCustomPalletCapacityOverrides(
        out IReadOnlyList<WpfProductionPalletCapacityOverride> capacityOverrides)
    {
        capacityOverrides = Array.Empty<WpfProductionPalletCapacityOverride>();
        var selectedLines = _lines
            .Where(line => line.Id > 0
                           && (_customPalletCapacityLineIds.Contains(line.Id)
                               || line.UseCustomPalletCapacity))
            .ToArray();
        if (selectedLines.Length == 0)
        {
            return true;
        }

        var result = new List<WpfProductionPalletCapacityOverride>(selectedLines.Length);
        for (var index = 0; index < selectedLines.Length; index++)
        {
            var line = selectedLines[index];
            if (!line.CanUseCustomPalletCapacity)
            {
                MessageBox.Show(
                    $"Для «{line.ItemName}» нестандартная палетизация недоступна. "
                    + "Строки общего HU / mixed pallet используют собственную схему.",
                    "Паллеты",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return false;
            }

            var dialog = new CustomPalletCapacityDialog(
                line.ItemName,
                index + 1,
                selectedLines.Length)
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true)
            {
                return false;
            }

            result.Add(new WpfProductionPalletCapacityOverride(line.Id, dialog.MaxQtyPerHu));
        }

        capacityOverrides = result;
        return true;
    }

    private void ClearCustomPalletCapacitySelections()
    {
        _customPalletCapacityLineIds.Clear();
        foreach (var line in _lines)
        {
            line.UseCustomPalletCapacity = false;
        }

        RefreshOrderLinesGridPreservingSelection();
    }

    private async void PlanPallets_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsurePalletPlanningReady())
        {
            return;
        }

        if (!await EnsureSavedForPalletActionAsync().ConfigureAwait(true))
        {
            return;
        }

        if (!_orderId.HasValue)
        {
            MessageBox.Show("Сначала сохраните заказ.", "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!TryPromptCustomPalletCapacityOverrides(out var capacityOverrides))
        {
            return;
        }

        PlanPalletsButton.IsEnabled = false;
        PrintPalletLabelsButton.IsEnabled = false;
        try
        {
            var decision = await RunPrePlanCoverageFlowAsync(_orderId.Value).ConfigureAwait(true);
            if (decision == PrePlanFlowDecision.Abort)
            {
                return;
            }

            int? activePalletCountBefore = null;
            var beforeOptionsResult = await _services.WpfProductionPalletApi.TryGetCancelPlanOptionsAsync(_orderId.Value).ConfigureAwait(true);
            if (beforeOptionsResult.IsSuccess)
            {
                activePalletCountBefore = beforeOptionsResult.Rows.Count;
            }

            var result = decision == PrePlanFlowDecision.PlanSafeOnly
                ? await _services.WpfProductionPalletApi.TryPlanOrderAsync(
                    _orderId.Value,
                    WpfProductionPalletPlanMode.SkipInternalSupply,
                    selectedCoverage: null,
                    capacityOverrides: capacityOverrides).ConfigureAwait(true)
                : decision == PrePlanFlowDecision.AdoptInternalThenPlan
                    ? await _services.WpfProductionPalletApi.TryPlanOrderAsync(
                        _orderId.Value,
                        WpfProductionPalletPlanMode.AdoptInternalThenPlan,
                        selectedCoverage: null,
                        capacityOverrides).ConfigureAwait(true)
                : decision == PrePlanFlowDecision.ApplySelectedCoverageThenPlan
                    ? await _services.WpfProductionPalletApi.TryPlanOrderAsync(
                        _orderId.Value,
                        WpfProductionPalletPlanMode.ApplySelectedCoverageThenPlan,
                        _pendingSelectedCoveragePlanRequest,
                        capacityOverrides).ConfigureAwait(true)
                : await _services.WpfProductionPalletApi.TryPlanOrderAsync(
                    _orderId.Value,
                    WpfProductionPalletPlanMode.Full,
                    selectedCoverage: null,
                    capacityOverrides: capacityOverrides).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                MessageBox.Show(result.Message, "Паллеты", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ClearCustomPalletCapacitySelections();

            if (decision == PrePlanFlowDecision.PlanSafeOnly
                && !string.Equals(result.Mode, "skip_internal_supply", StringComparison.OrdinalIgnoreCase))
            {
                _services.AppLogger.Error(
                    $"Server did not confirm skip_internal_supply mode for order_id={_orderId.Value}: mode='{result.Mode}'.");
                MessageBox.Show(
                    "Сервер не подтвердил режим «только позиции без предупреждения». Возможно, сформирован полный план — проверьте паллеты заказа.",
                    "Паллеты",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            if (decision == PrePlanFlowDecision.AdoptInternalThenPlan
                && !string.Equals(result.Mode, "adopt_internal_then_plan", StringComparison.OrdinalIgnoreCase))
            {
                _services.AppLogger.Error(
                    $"Server did not confirm adopt_internal_then_plan mode for order_id={_orderId.Value}: mode='{result.Mode}'.");
                MessageBox.Show(
                    "Сервер не подтвердил перенос planned HU из внутреннего заказа. Проверьте паллеты заказа.",
                    "Паллеты",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            if (decision == PrePlanFlowDecision.ApplySelectedCoverageThenPlan
                && !string.Equals(result.Mode, "apply_selected_coverage_then_plan", StringComparison.OrdinalIgnoreCase))
            {
                _services.AppLogger.Error(
                    $"Server did not confirm apply_selected_coverage_then_plan mode for order_id={_orderId.Value}: mode='{result.Mode}'.");
                MessageBox.Show(
                    "Сервер не подтвердил применение выбранного покрытия. Проверьте паллеты заказа.",
                    "Паллеты",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            var skippedSummary = BuildSkippedLinesSummary(result.SkippedLinesOrEmpty);
            if (!result.ProductionRequired)
            {
                var infoMessage = string.IsNullOrEmpty(skippedSummary)
                    ? result.Message
                    : $"{result.Message}{Environment.NewLine}{Environment.NewLine}{skippedSummary}";
                MessageBox.Show(infoMessage, "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
                LoadOrder();
                OrderStateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            var hasPalletPlan = result.PlannedPalletCount > 0 || HasOpenProductionPalletPlan(_orderId.Value);
            if (!hasPalletPlan)
            {
                _services.AppLogger.Error(
                    $"Production pallet plan returned success without pallets for order_id={_orderId.Value}: " +
                    $"planned_pallet_count={result.PlannedPalletCount}, prd_doc_id={result.PrdDocId}, was_existing={result.WasExisting}");
                MessageBox.Show(
                    "Сервер подтвердил операцию, но план паллет не создан. Проверьте строки заказа и max_qty_per_hu.",
                    "Паллеты",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            int? activePalletCountAfter = null;
            var afterOptionsResult = await _services.WpfProductionPalletApi.TryGetCancelPlanOptionsAsync(_orderId.Value).ConfigureAwait(true);
            if (afterOptionsResult.IsSuccess)
            {
                activePalletCountAfter = afterOptionsResult.Rows.Count;
            }

            var printRowsResult = await _services.WpfProductionPalletApi.TryGetPrintRowsAsync(_orderId.Value).ConfigureAwait(true);
            if (!printRowsResult.IsSuccess)
            {
                _services.AppLogger.Error(
                    $"Production pallet print rows failed after plan for order_id={_orderId.Value}: {printRowsResult.Message}");
            }
            else if (printRowsResult.Rows.Count == 0)
            {
                _services.AppLogger.Error(
                    $"Production pallet print rows empty after plan for order_id={_orderId.Value}, planned_pallet_count={result.PlannedPalletCount}");
            }

            string palletCountMessage;
            if (activePalletCountBefore.HasValue && activePalletCountAfter.HasValue)
            {
                palletCountMessage =
                    $"Добавлено паллет: {Math.Max(0, activePalletCountAfter.Value - activePalletCountBefore.Value)}{Environment.NewLine}" +
                    $"Всего активных паллет в плане: {activePalletCountAfter.Value}";
            }
            else if (activePalletCountAfter.HasValue)
            {
                palletCountMessage = $"Всего паллет в плане: {activePalletCountAfter.Value}";
            }
            else
            {
                palletCountMessage = $"Всего паллет в плане: {result.PlannedPalletCount}";
            }

            var message =
                $"{result.Message}{Environment.NewLine}{Environment.NewLine}" +
                $"{palletCountMessage}{Environment.NewLine}" +
                $"Запланировано количество: {FormatQty(result.PlannedQty)}{Environment.NewLine}" +
                $"Осталось наполнить: {FormatQty(result.RemainingQty)}";
            if (!string.IsNullOrEmpty(skippedSummary))
            {
                message = $"{message}{Environment.NewLine}{Environment.NewLine}{skippedSummary}";
            }

            var adoptedSummary = BuildAdoptedInternalHusSummary(result.AdoptedInternalPlannedHusOrEmpty, result.ReprintRequiredHusOrEmpty);
            if (!string.IsNullOrEmpty(adoptedSummary))
            {
                message = $"{message}{Environment.NewLine}{Environment.NewLine}{adoptedSummary}";
            }

            if (result.BoundWarehouseHusOrEmpty.Count > 0)
            {
                message = $"{message}{Environment.NewLine}{Environment.NewLine}" +
                          $"Привязано складских HU: {result.BoundWarehouseHuCount}, количество {FormatQty(result.BoundWarehouseQty)}";
            }

            MessageBox.Show(message, "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
            LoadOrder();
            OrderStateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            UpdatePalletButtons();
        }
    }

    private enum PrePlanFlowDecision
    {
        Abort,
        PlanFull,
        PlanSafeOnly,
        AdoptInternalThenPlan,
        ApplySelectedCoverageThenPlan
    }

    private async Task<PrePlanFlowDecision> RunPrePlanCoverageFlowAsync(long orderId)
    {
        _pendingSelectedCoveragePlanRequest = null;
        if (_order?.Type != OrderType.Customer)
        {
            return PrePlanFlowDecision.PlanFull;
        }

        var preview = await _services.WpfProductionPalletApi.TryGetPrePlanCoveragePreviewAsync(orderId).ConfigureAwait(true);
        if (!preview.IsSuccess)
        {
            if (preview.IsEndpointMissing)
            {
                _services.AppLogger.Error(
                    $"Pre-plan coverage preview endpoint is not available on server for order_id={orderId}: {preview.Message}");
                return PrePlanFlowDecision.PlanFull;
            }

            _services.AppLogger.Error(
                $"Pre-plan coverage preview failed for order_id={orderId}: {preview.Message}");
            var neutral = PrePlanCoverageDialog.CreateNeutral(
                "Не удалось проверить складские HU и ожидаемый INTERNAL-выпуск.",
                "Всё равно сформировать план?");
            neutral.Owner = this;
            return neutral.ShowDialog() == true && neutral.SelectedAction == PrePlanDialogAction.PlanAll
                ? PrePlanFlowDecision.PlanFull
                : PrePlanFlowDecision.Abort;
        }

        var hasUnifiedCandidates = preview.WarehouseHuCandidatesOrEmpty.Count > 0
                                   || preview.InternalPlannedHuCandidatesOrEmpty.Count > 0;
        if (!preview.HasWarning && !hasUnifiedCandidates)
        {
            return PrePlanFlowDecision.PlanFull;
        }

        var projectedAdoptionSummary = BuildProjectedAdoptionSummary(preview.AdoptableInternalPlannedHusOrEmpty);
        var dialogMessage = string.IsNullOrWhiteSpace(preview.WarningMessage)
            ? "Можно применить доступное покрытие перед формированием паллетного плана."
            : preview.WarningMessage;
        if (!string.IsNullOrEmpty(projectedAdoptionSummary))
        {
            dialogMessage = $"{dialogMessage}{Environment.NewLine}{Environment.NewLine}{projectedAdoptionSummary}";
        }

        var dialog = new PrePlanCoverageDialog(
            preview,
            dialogMessage,
            "Выберите покрытие и действие.",
            showPlanSafeOnly: preview.HasWarning,
            planSafeOnlyEnabled: preview.SafeLineCount > 0)
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true)
        {
            return PrePlanFlowDecision.Abort;
        }

        switch (dialog.SelectedAction)
        {
            case PrePlanDialogAction.PlanAll:
                return PrePlanFlowDecision.PlanFull;
            case PrePlanDialogAction.PlanSafeOnly:
                return PrePlanFlowDecision.PlanSafeOnly;
            case PrePlanDialogAction.ApplySelectedCoverageThenPlan:
                _pendingSelectedCoveragePlanRequest = dialog.BuildSelectedCoverageRequest();
                return PrePlanFlowDecision.ApplySelectedCoverageThenPlan;
            default:
                return PrePlanFlowDecision.Abort;
        }
    }

    private static string BuildProjectedAdoptionSummary(IReadOnlyList<WpfProjectedAdoptionHu> rows)
    {
        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>
        {
            "Будут перенесены planned HU из внутреннего заказа:"
        };
        foreach (var row in rows)
        {
            var reprint = row.WillRequireReprint ? " — требуется перепечатка" : string.Empty;
            lines.Add($"• {row.HuCode}: {row.ItemName}, {FormatQty(row.PlannedQty)}, заказ {row.SourceOrderRef}, статус {row.Status}{reprint}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildAdoptedInternalHusSummary(
        IReadOnlyList<WpfProjectedAdoptionHu> adoptedRows,
        IReadOnlyList<WpfProjectedAdoptionHu> reprintRows)
    {
        if (adoptedRows.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>
        {
            $"Перенесено HU из внутреннего заказа: {adoptedRows.Count}"
        };
        if (reprintRows.Count > 0)
        {
            lines.Add("Требуют перепечатки под клиентский заказ:");
            lines.AddRange(reprintRows.Select(row => $"• {row.HuCode}"));
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildSkippedLinesSummary(IReadOnlyList<WpfProductionPalletPlanSkippedLine> skippedLines)
    {
        if (skippedLines.Count == 0)
        {
            return string.Empty;
        }

        var rows = new List<string> { "Пропущено по ожидаемому внутреннему выпуску:" };
        foreach (var line in skippedLines)
        {
            if (string.Equals(line.SkippedReason, "mixed_group_contains_expected_internal_supply", StringComparison.OrdinalIgnoreCase))
            {
                var trigger = skippedLines.FirstOrDefault(candidate =>
                    candidate.CustomerOrderLineId == line.TriggeredByOrderLineId);
                var triggerText = trigger != null
                    ? $", т.к. «{trigger.ItemName}» ожидается из внутреннего выпуска"
                    : string.Empty;
                rows.Add($"• {line.ItemName} — группа общего HU пропущена целиком{triggerText}");
                continue;
            }

            var internalRefs = string.Join(", ", line.InternalRefs.Select(reference => $"заказ {reference.InternalOrderRef}"));
            rows.Add(string.IsNullOrEmpty(internalRefs)
                ? $"• {line.ItemName} — ожидается из внутреннего выпуска"
                : $"• {line.ItemName} — ожидается из внутреннего выпуска ({internalRefs})");
        }

        return string.Join(Environment.NewLine, rows);
    }

    private async void DeletePalletPlan_Click(object sender, RoutedEventArgs e)
    {
        if (!_orderId.HasValue)
        {
            MessageBox.Show("Сначала сохраните заказ.", "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!await EnsureSavedForPalletActionAsync().ConfigureAwait(true))
        {
            return;
        }

        if (!HasOpenProductionPalletPlan(_orderId.Value))
        {
            MessageBox.Show("План паллет не найден.", "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var optionsResult = await _services.WpfProductionPalletApi.TryGetCancelPlanOptionsAsync(_orderId.Value).ConfigureAwait(true);
        if (!optionsResult.IsSuccess)
        {
            MessageBox.Show(optionsResult.Message, "Паллеты", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (optionsResult.Rows.Count == 0)
        {
            MessageBox.Show("План паллет не найден.", "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new ProductionPalletPlanDeleteSelectionWindow(optionsResult.Rows)
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var selectedPalletIds = dialog.SelectedPalletIds;
        if (selectedPalletIds.Count == 0)
        {
            MessageBox.Show("Нет выбранных паллет для удаления.", "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _services.AppLogger.Info($"Selected production pallet delete for order_id={_orderId.Value}: pallet_ids={string.Join(",", selectedPalletIds)}");



        DeletePalletPlanButton.IsEnabled = false;
        PlanPalletsButton.IsEnabled = false;
        PrintPalletLabelsButton.IsEnabled = false;
        try
        {
            var result = await _services.WpfProductionPalletApi.TryCancelPlanAsync(_orderId.Value, selectedPalletIds).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                MessageBox.Show(result.Message, "Паллеты", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var idsText = result.RemovedPalletIds.Count == 0
                ? string.Empty
                : $"{Environment.NewLine}Убраны из текущего плана pallet_id: {string.Join(", ", result.RemovedPalletIds)}";
            if (result.SkippedPalletIds.Count > 0)
            {
                idsText += $"{Environment.NewLine}Пропущены pallet_id: {string.Join(", ", result.SkippedPalletIds)}";
            }

            MessageBox.Show(
                $"{result.Message}{Environment.NewLine}{Environment.NewLine}" +
                $"Убрано паллет из плана: {result.RemovedPalletCount}{Environment.NewLine}" +
                $"Убрано строк из текущего выпуска: {result.RemovedLineCount}{idsText}",
                "Паллеты",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            LoadOrder();
        }
        finally
        {
            UpdatePalletButtons();
        }
    }

    private async void PrintPalletLabels_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsurePalletPrintReady())
        {
            return;
        }

        if (!await EnsureSavedForPalletActionAsync().ConfigureAwait(true))
        {
            return;
        }

        if (!_orderId.HasValue)
        {
            MessageBox.Show("Сначала сохраните заказ.", "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PlanPalletsButton.IsEnabled = false;
        PrintPalletLabelsButton.IsEnabled = false;
        try
        {
            var rowsResult = await _services.WpfProductionPalletApi.TryGetPrintRowsAsync(_orderId.Value).ConfigureAwait(true);
            if (!rowsResult.IsSuccess)
            {
                MessageBox.Show(rowsResult.Message, "Паллеты", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (rowsResult.Rows.Count == 0)
            {
                var emptyMessage = HasOpenProductionPalletPlan(_orderId.Value)
                    ? "План паллет есть, но сервер не вернул строки для печати. Проверьте журнал приложения."
                    : _order?.Type == OrderType.Customer
                        ? "Нет привязанных HU для печати. Сначала привяжите HU к заказу или сформируйте план паллет."
                        : "Сначала сформируйте план паллет";
                _services.AppLogger.Error(
                    $"Production pallet print rows empty for order_id={_orderId.Value}, order_type={_order?.Type}, has_open_plan={HasOpenProductionPalletPlan(_orderId.Value)}");
                MessageBox.Show(emptyMessage, "Паллеты", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var printRows = rowsResult.Rows;
            var coreRows = printRows
                .Select(row => new FlowStock.Core.Models.ProductionPalletPrintRow
                {
                    PalletId = row.PalletId,
                    OrderId = row.OrderId,
                    OrderRef = row.OrderRef,
                    ClientName = row.ClientName,
                    PrdDocId = 0,
                    PrdRef = row.PrdRef,
                    HuCode = row.HuCode,
                    ItemId = 0,
                    ItemName = row.ItemName,
                    Brand = row.Brand,
                    StorageConditions = row.StorageConditions,
                    Qty = row.Qty,
                    Uom = row.Uom,
                    PalletNo = row.PalletNo,
                    PalletCount = row.PalletCount,
                    StoragePlace = row.StoragePlace,
                    ProductionDate = row.ProductionDate,
                    Comment = row.Comment,
                    IsMixedPallet = row.IsMixedPallet,
                    Composition = row.Composition,
                    Status = row.Status,
                    SourceType = row.SourceType
                })
                .ToArray();
            var groups = FlowStock.Core.Services.PalletLabelPrintSelectionService.BuildGroups(coreRows);
            var savedCopies = _services.Settings.Load().PalletLabels.Copies;
            var dialog = new PalletLabelPrintSelectionWindow(groups, savedCopies)
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            var selectedRows = dialog.MapSelectedRows(printRows);
            if (selectedRows.Count == 0)
            {
                MessageBox.Show("Выберите хотя бы одну паллетную этикетку", "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Параметры текущего запуска печати (дата изготовления и номер партии) переопределяют
            // значения, пришедшие от API, и применяются ко всем выбранным этикеткам. Исходные
            // строки не мутируются — хелпер возвращает новые экземпляры.
            var rowsToPrint = PalletLabelPrintRowFactory.ApplyPrintParameters(
                selectedRows,
                dialog.ProductionDate,
                dialog.BatchNumber);

            var copies = dialog.Copies;
            var settingsToSave = _services.Settings.Load();
            settingsToSave.PalletLabels.Copies = copies;
            _services.Settings.Save(settingsToSave);

            var printResult = await Task.Run(() => _services.PalletLabelPrinter.Print(rowsToPrint, copies)).ConfigureAwait(true);
            if (!printResult.IsSuccess)
            {
                MessageBox.Show(printResult.Message, "Паллеты", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (_order?.Type != OrderType.Customer || HasOpenProductionPalletPlan(_orderId.Value))
            {
                var selectedPalletIds = dialog.SelectedProductionPalletIds;
                if (selectedPalletIds.Count > 0)
                {
                    var markResult = await _services.WpfProductionPalletApi.TryMarkPrintedAsync(_orderId.Value, selectedPalletIds).ConfigureAwait(true);
                    if (!markResult.IsSuccess)
                    {
                        MessageBox.Show(
                            $"Паллетные этикетки отправлены на печать, но сервер не подтвердил статус PRINTED: {markResult.Error}",
                            "Паллеты",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                        return;
                    }
                }
            }

            MessageBox.Show("Паллетные этикетки отправлены на печать", "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
            LoadOrder();
        }
        finally
        {
            UpdatePalletButtons();
        }
    }

    private bool TrySaveOrder(bool showFeedback)
    {
        if (!TryGetHeaderValues(allowBlankOrderRef: false, out var orderRef, out var type, out var partnerId, out var dueDate, out var comment))
        {
            return false;
        }

        try
        {
            if (_orderId.HasValue)
            {
                return TryUpdateOrderViaServer(_orderId.Value, orderRef, type, partnerId, dueDate, comment, showFeedback);
            }

            return TryCreateOrderViaServer(orderRef, type, partnerId, dueDate, comment, showFeedback);
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(ex.Message, "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Заказы", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private bool TryUpdateOrderViaServer(
        long orderId,
        string orderRef,
        OrderType type,
        long? partnerId,
        DateTime? dueDate,
        string? comment,
        bool showFeedback,
        IReadOnlyList<OrderLineView>? linesOverride = null)
    {
        var result = UpdateOrderViaServerRaw(orderId, orderRef, type, partnerId, dueDate, comment, linesOverride);
        return ApplyUpdateOrderResult(result, showFeedback);
    }

    private bool ApplyUpdateOrderResult(WpfUpdateOrderResult result, bool showFeedback, bool reloadAfterPersist = true)
    {
        if (!result.IsSuccess)
        {
            if (OrderLineEditPrevalidation.ShouldReloadLineMetricsAfterFailedPersist(false))
            {
                TryRefreshPersistedOrderLineMetricsFromApi(GetSelectedOrderType());
            }

            ShowUpdateOrderError(result);
            return false;
        }

        if (result.Response == null || result.Response.OrderId <= 0)
        {
            MessageBox.Show("Сервер вернул неполный ответ при обновлении заказа.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        _orderId = result.Response.OrderId;

        if (reloadAfterPersist)
            ReloadCanonicalOrderStateAfterPersist(_selectedLine?.Id);
        else
            _hasUnsavedChanges = false;

        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            MessageBox.Show(result.Message, "Заказы", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        if (showFeedback)
        {
            SaveStatusText.Text = "Сохранено";
        }

        return true;
    }

    private WpfUpdateOrderResult UpdateOrderViaServerRaw(
        long orderId,
        string orderRef,
        OrderType type,
        long? partnerId,
        DateTime? dueDate,
        string? comment,
        IReadOnlyList<OrderLineView>? linesOverride = null)
    {
        return _services.WpfUpdateOrders.UpdateOrderAsync(
                new WpfUpdateOrderContext(
                    orderId,
                    string.IsNullOrWhiteSpace(orderRef) ? null : orderRef,
                    type,
                    partnerId,
                    dueDate,
                    OrderStatus.InProgress,
                    comment,
                    linesOverride ?? _lines.ToList(),
                    false))
            .ConfigureAwait(false)
            .GetAwaiter()
            .GetResult();
    }

    private static void ShowUpdateOrderError(WpfUpdateOrderResult result)
    {
        var icon = result.Kind is WpfUpdateOrderResultKind.Timeout or WpfUpdateOrderResultKind.ServerUnavailable
            ? MessageBoxImage.Error
            : MessageBoxImage.Warning;
        MessageBox.Show(result.Message, "Заказы", MessageBoxButton.OK, icon);
    }

    private bool TryCreateOrderViaServer(
        string orderRef,
        OrderType type,
        long? partnerId,
        DateTime? dueDate,
        string? comment,
        bool showFeedback)
    {
        var result = _services.WpfCreateOrders.CreateOrderAsync(
                new WpfCreateOrderContext(
                    string.IsNullOrWhiteSpace(orderRef) ? null : orderRef,
                    type,
                    partnerId,
                    dueDate,
                    OrderStatus.InProgress,
                    comment,
                    _lines.ToList(),
                    false))
            .ConfigureAwait(false)
            .GetAwaiter()
            .GetResult();

        if (!result.IsSuccess)
        {
            var icon = result.Kind is WpfCreateOrderResultKind.Timeout or WpfCreateOrderResultKind.ServerUnavailable
                ? MessageBoxImage.Error
                : MessageBoxImage.Warning;
            MessageBox.Show(result.Message, "Заказы", MessageBoxButton.OK, icon);
            return false;
        }

        if (result.Response == null || result.Response.OrderId <= 0)
        {
            MessageBox.Show("Сервер вернул неполный ответ при создании заказа.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        _orderId = result.Response.OrderId;
        LoadOrder();

        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            MessageBox.Show(result.Message, "Заказы", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        if (showFeedback)
        {
            SaveStatusText.Text = "Сохранено";
        }

        return true;
    }

    private bool TryApplyHuReservationsAfterSave()
    {
        if (GetSelectedOrderType() != OrderType.Customer || !_orderId.HasValue)
        {
            return true;
        }

        SyncHuBindingLines();
        _huBinding.RefreshCandidatesForApply();
        var applyLines = _huBinding.BuildApplyLines();
        if (applyLines.Count == 0)
        {
            return true;
        }

        return TryApplyHuReservationLines(applyLines, reloadAfterSuccess: false);
    }

    private bool ConfirmAndApplyCustomerWarehouseHuProposal()
    {
        try
        {
            if (_order?.Type != OrderType.Customer || !_orderId.HasValue)
            {
                return true;
            }

            SyncHuBindingLines();
            _huBinding.RefreshCandidatesForApply();
            var dialog = new CustomerHuReservationProposalWindow(_huBinding.Lines)
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true)
            {
                if (dialog.HasFatalError)
                {
                    LoadOrder(CaptureSelectedOrderLineId());
                }

                return false;
            }

            return TryApplyHuReservationLines(dialog.BuildApplyLines(), reloadAfterSuccess: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Не удалось подтвердить привязку складских остатков.{Environment.NewLine}{ex.Message}",
                "Привязка HU",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            LoadOrder(CaptureSelectedOrderLineId());
            return false;
        }
    }

    private bool TryApplyHuReservationLines(
        IReadOnlyList<WpfHuReservationApplyLineRequest> applyLines,
        bool reloadAfterSuccess)
    {
        if (!_orderId.HasValue || applyLines.Count == 0)
        {
            return true;
        }

        try
        {
            if (!_services.WpfReadApi.TryApplyHuReservations(_orderId.Value, applyLines, out _, out var error))
            {
                MessageBox.Show(
                    BuildHuReservationApplyErrorMessage(error),
                    "Привязка HU",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                LoadOrder(CaptureSelectedOrderLineId());
                return false;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Не удалось применить привязку HU.{Environment.NewLine}{ex.Message}",
                "Привязка HU",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            LoadOrder(CaptureSelectedOrderLineId());
            return false;
        }

        _huBinding.MarkApplyCommitted();
        if (reloadAfterSuccess)
        {
            LoadOrder(CaptureSelectedOrderLineId());
        }
        else
        {
            SyncHuBindingLines();
        }

        return true;
    }

    private static string BuildHuReservationApplyErrorMessage(WpfHuReservationApplyError? error)
    {
        if (error == null)
        {
            return "Сервер отклонил привязку HU. Проверьте выбор HU и повторите сохранение.";
        }

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(error.Message))
        {
            parts.Add(error.Message);
        }
        else if (!string.IsNullOrWhiteSpace(error.ErrorCode))
        {
            parts.Add(error.ErrorCode);
        }

        if (error.Problems.Count > 0)
        {
            parts.Add(string.Join(Environment.NewLine, error.Problems));
        }

        return parts.Count == 0
            ? "Сервер отклонил привязку HU."
            : string.Join(Environment.NewLine + Environment.NewLine, parts);
    }

    private void SyncHuBindingLines(bool reloadReservations = true)
    {
        if (GetSelectedOrderType() != OrderType.Customer)
        {
            return;
        }

        PreserveSelectedOrderLine(
            () => _huBinding.SetOrderContext(_orderId, OrderType.Customer, _lines, reloadReservations));
    }

    private void AddLine_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureEditable())
        {
            return;
        }

        if (GetSelectedOrderType() == OrderType.Customer
            && !TryGetSelectedCustomerPartner(out _))
        {
            MessageBox.Show(
                "Сначала выберите контрагента клиентского заказа.",
                "Заказы",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            PartnerCombo.Focus();
            return;
        }

        var selectableItems = _services.WpfReadApi.TryGetItems(null, out var apiItems)
            ? apiItems.Where(item => item.IsActive).ToArray()
            : Array.Empty<Item>();
        var picker = new ItemPickerWindow(_services, selectableItems)
        {
            Owner = this,
            KeepOpenOnSelect = true
        };
        picker.ItemPicked += async (_, item) => await AddOrderLineAsync(item, picker).ConfigureAwait(true);
        picker.ShowDialog();
    }

    private async Task AddOrderLineAsync(Item item, Window owner)
    {
        var orderType = GetSelectedOrderType();
        var purpose = orderType == OrderType.Internal
            ? ProductionLinePurpose.InternalStock
            : ProductionLinePurpose.CustomerOrder;
        var existingLine = _lines.FirstOrDefault(line => line.ItemId == item.Id);
        if (existingLine != null)
        {
            SelectOrderLine(existingLine);
            MessageBox.Show(
                $"Строка с товаром \"{existingLine.ItemName}\" уже добавлена. Измените количество в существующей строке при необходимости.",
                "Заказы",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var packagings = _services.WpfPackagingApi.TryGetPackagings(item.Id, includeInactive: false, out var apiPackagings)
            ? apiPackagings
            : Array.Empty<ItemPackaging>();
        var defaultUomCode = ResolveDefaultUomCode(item, packagings);
        CommercialTermsPreview? preview = null;
        if (orderType == OrderType.Customer)
        {
            if (!TryGetSelectedCustomerPartner(out var partner))
            {
                return;
            }

            try
            {
                preview = await _services.WpfCommercialCatalogApi
                    .GetPreviewAsync(partner.Id, item.Id)
                    .ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Не удалось получить коммерческие условия.{Environment.NewLine}{ex.Message}",
                    "Заказы",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
        }

        var previewDecision = CommercialLineEditPolicy.ForNewLine(preview);
        if (previewDecision.BlockAddingLine)
        {
            MessageBox.Show(
                previewDecision.IssueMessage
                ?? "Для товара не настроена действующая ставка НДС продажи. Проверьте карточку товара.",
                "Коммерческие условия",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var qtyDialog = new QuantityUomDialog(
            item.BaseUom,
            packagings,
            1,
            defaultUomCode,
            showCommercialTerms: orderType == OrderType.Customer,
            automaticUnitPriceGross: preview?.AutomaticUnitPriceGross,
            priceSourceDisplay: GetPriceSourceDisplay(preview?.PriceSource),
            vatRate: preview?.VatRate,
            commercialIssue: preview?.IssueMessage,
            requirePriceForSave: orderType == OrderType.Customer)
        {
            Owner = owner
        };
        if (qtyDialog.ShowDialog() != true)
        {
            return;
        }

        var qtyBase = qtyDialog.QtyBase;
        var line = new OrderLineView
        {
            ItemId = item.Id,
            ItemName = item.Name,
            Barcode = item.Barcode,
            Gtin = item.Gtin,
            QtyOrdered = qtyBase,
            ProductionPurpose = purpose,
            ChangeUnitPriceGross = qtyDialog.ChangeUnitPriceGross,
            UnitPriceGross = qtyDialog.ChangeUnitPriceGross ? qtyDialog.UnitPriceGross : null
        };
        _lines.Add(line);
        if (!qtyDialog.ChangeUnitPriceGross && preview?.AutomaticUnitPriceGross is decimal automaticPrice)
        {
            _automaticPricePreviews[line] = automaticPrice;
        }

        RefreshLineMetrics();
        if (orderType == OrderType.Customer)
        {
            _huBinding.NotifyLineChanged(line);
        }

        MarkDirty();
    }

    private void SelectOrderLine(OrderLineView line)
    {
        var gridItem = line.Id > 0
            ? ResolveGridItemForLineId(line.Id)
            : GetSelectedOrderType() == OrderType.Customer
                ? _huBinding.Lines.FirstOrDefault(row => ReferenceEquals(row.Line, line))
                : line;
        ApplySelectedOrderLine(gridItem, line);
    }

    private long? CaptureSelectedOrderLineId()
    {
        var line = GetSelectedOrderLine() ?? _selectedLine;
        return line?.Id > 0 ? line.Id : null;
    }

    private object? ResolveGridItemForLineId(long lineId)
    {
        return GetSelectedOrderType() == OrderType.Customer
            ? _huBinding.Lines.FirstOrDefault(row => row.Line.Id == lineId)
            : _lines.FirstOrDefault(line => line.Id == lineId);
    }

    private void RestoreSelectedOrderLineById(long? lineId)
    {
        _orderLineSelectionRestoreGeneration++;
        RestoreSelectedOrderLineByIdCore(lineId);
    }

    private void RestoreSelectedOrderLineByIdDeferred(long? lineId)
    {
        var generation = ++_orderLineSelectionRestoreGeneration;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (generation == _orderLineSelectionRestoreGeneration)
            {
                RestoreSelectedOrderLineByIdCore(lineId);
            }
        }));
    }

    private void RestoreSelectedOrderLineByIdCore(long? lineId)
    {
        var gridItem = lineId.HasValue && lineId.Value > 0
            ? ResolveGridItemForLineId(lineId.Value)
            : null;
        if (!TryGetLineFromGridContext(gridItem, out var line))
        {
            ApplySelectedOrderLine(null, null);
            return;
        }

        ApplySelectedOrderLine(gridItem, line);
    }

    private void ApplySelectedOrderLine(object? gridItem, OrderLineView? line)
    {
        var previousSuppress = _suppressOrderLineSelectionChanged;
        _suppressOrderLineSelectionChanged = true;
        try
        {
            OrderLinesGrid.SelectedItem = gridItem;
            _selectedLine = line;
            if (gridItem != null)
            {
                OrderLinesGrid.ScrollIntoView(gridItem);
            }
        }
        finally
        {
            _suppressOrderLineSelectionChanged = previousSuppress;
        }

        UpdateSelectedOrderLineUi();
    }

    private void PreserveSelectedOrderLine(Action update, bool restoreDeferred = false)
    {
        var selectedLineId = CaptureSelectedOrderLineId();
        var columnWidths = CaptureOrderLinesGridColumnWidths();
        var previousSuppress = _suppressOrderLineSelectionChanged;
        _suppressOrderLineSelectionChanged = true;
        try
        {
            update();
        }
        finally
        {
            _suppressOrderLineSelectionChanged = previousSuppress;
        }

        if (restoreDeferred)
        {
            RestoreSelectedOrderLineByIdDeferred(selectedLineId);
        }
        else
        {
            RestoreSelectedOrderLineById(selectedLineId);
        }

        RestoreOrderLinesGridColumnWidthsDeferred(columnWidths);
    }

    private Dictionary<DataGridColumn, double> CaptureOrderLinesGridColumnWidths()
    {
        return OrderLinesGrid.Columns
            .Where(column => column.Visibility == Visibility.Visible && column.ActualWidth > 0)
            .ToDictionary(column => column, column => column.ActualWidth);
    }

    private void RestoreOrderLinesGridColumnWidths(IReadOnlyDictionary<DataGridColumn, double> columnWidths)
    {
        foreach (var column in OrderLinesGrid.Columns)
        {
            if (columnWidths.TryGetValue(column, out var width) && width > 0)
            {
                column.Width = new DataGridLength(width, DataGridLengthUnitType.Pixel);
            }
        }
    }

    private void RestoreOrderLinesGridColumnWidthsDeferred(IReadOnlyDictionary<DataGridColumn, double> columnWidths)
    {
        var generation = ++_orderLinesGridColumnWidthRestoreGeneration;
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (generation != _orderLinesGridColumnWidthRestoreGeneration)
                {
                    return;
                }

                RestoreOrderLinesGridColumnWidths(columnWidths);
            }),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void SetOrderLinesGridItemsSourcePreservingSelection()
    {
        System.Collections.IEnumerable source = GetSelectedOrderType() == OrderType.Customer
            ? _huBinding.Lines
            : _lines;
        if (ReferenceEquals(OrderLinesGrid.ItemsSource, source))
        {
            return;
        }

        PreserveSelectedOrderLine(() => OrderLinesGrid.ItemsSource = source, restoreDeferred: true);
    }

    private void RefreshOrderLinesGridPreservingSelection()
    {
        PreserveSelectedOrderLine(() => OrderLinesGrid.Items.Refresh(), restoreDeferred: true);
    }

    private void ForceOrderLinesGridRefresh()
    {
        SetOrderLinesGridItemsSourcePreservingSelection();
        UpdateEmptyState();
    }

    private async void EditLine_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isQtyPersistInProgress || !EnsureEditable())
            {
                return;
            }

            var selectedLine = _selectedLine;
            if (selectedLine == null)
            {
                MessageBox.Show("Выберите строку.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var lineId = selectedLine.Id;
            var item = (_services.WpfReadApi.TryGetItems(null, out var apiItems) ? apiItems : Array.Empty<Item>())
                .FirstOrDefault(candidate => candidate.Id == selectedLine.ItemId);
            if (item == null)
            {
                MessageBox.Show("Товар не найден.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var packagings = _services.WpfPackagingApi.TryGetPackagings(item.Id, includeInactive: false, out var apiPackagings)
                ? apiPackagings
                : Array.Empty<ItemPackaging>();
            var defaultUomCode = ResolveDefaultUomCode(item, packagings);
            var oldQty = selectedLine.QtyOrdered;
            var orderType = GetSelectedOrderType();
            var qtyDialog = new QuantityUomDialog(
                item.BaseUom,
                packagings,
                oldQty,
                defaultUomCode,
                showCommercialTerms: orderType == OrderType.Customer,
                vatRate: selectedLine.VatRate,
                currentUnitPriceGross: OrderCommercialSummary.ResolvePrice(selectedLine, GetAutomaticPricePreview(selectedLine)),
                commercialTermsLocked: selectedLine.CommercialTermsLocked,
                requirePriceForSave: false)
            {
                Owner = this
            };
            if (qtyDialog.ShowDialog() != true)
            {
                return;
            }

            var newQty = qtyDialog.QtyBase;
            if (OrderLineEditPrevalidation.ShouldBlockLocalQtyApply(
                    TryValidateLineQtyChange(selectedLine, newQty, orderType, out var validationMessage)))
            {
                MessageBox.Show(
                    validationMessage ?? "Нельзя уменьшить количество ниже уже заполненного/выпущенного объема.",
                    "Заказы",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (orderType == OrderType.Customer && qtyDialog.ChangeUnitPriceGross)
            {
                selectedLine.ChangeUnitPriceGross = true;
                selectedLine.UnitPriceGross = qtyDialog.UnitPriceGross;
                ApplyLocalLineQtyChange(selectedLine, newQty, orderType);
                if (_orderId.HasValue)
                {
                    TrySaveOrder(showFeedback: false);
                }
                return;
            }

            if ((orderType == OrderType.Internal || orderType == OrderType.Customer)
                && _orderId.HasValue
                && lineId > 0
                && Math.Abs(oldQty - newQty) > QtyTolerance)
            {
                IReadOnlyList<string>? selectedHuCodes = null;
                if (orderType == OrderType.Customer
                    && newQty < oldQty - QtyTolerance
                    && !TryConfirmCustomerReservedHuReduction(selectedLine, oldQty, newQty, out newQty, out selectedHuCodes))
                {
                    return;
                }

                await TryPersistOrderLineQtyChangeAsync(lineId, oldQty, newQty, selectedHuCodes).ConfigureAwait(true);
                return;
            }

            ApplyLocalLineQtyChange(selectedLine, newQty, orderType);
        }
        catch (Exception ex)
        {
            _services.AppLogger.Error("Order line qty edit failed", ex);
            MessageBox.Show(
                $"Не удалось изменить количество строки. Состояние заказа будет обновлено с сервера.{Environment.NewLine}{ex.Message}",
                "Заказы",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            if (_orderId.HasValue)
            {
                ReloadCanonicalOrderStateAfterPersist(_selectedLine?.Id);
            }
        }
    }

    private void ApplyLocalLineQtyChange(OrderLineView line, double newQty, OrderType orderType)
    {
        line.QtyOrdered = newQty;
        MarkDirty();
        RefreshLineMetrics();
        if (orderType == OrderType.Customer)
        {
            _huBinding.NotifyLineChanged(line);
        }

        RefreshOrderLinesGridPreservingSelection();
    }

    private bool TryConfirmCustomerReservedHuReduction(
        OrderLineView line,
        double oldQty,
        double requestedQty,
        out double normalizedQty,
        out IReadOnlyList<string>? selectedHuCodes)
    {
        normalizedQty = requestedQty;
        selectedHuCodes = null;
        if (!_orderId.HasValue || line.Id <= 0)
        {
            return true;
        }

        try
        {
            SyncHuBindingLines();
            var presentation = _huBinding.Lines.FirstOrDefault(row => row.Line.Id == line.Id);
            var state = presentation?.State;
            if (state == null || state.BoundQty <= QtyTolerance)
            {
                return true;
            }

            var selected = state.SelectedHuCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var options = state.GetPickerCandidates()
                .Where(candidate => selected.Contains(candidate.HuCode))
                .Select((candidate, index) => new CustomerReservedHuReductionOption(
                    candidate.HuCode,
                    candidate.Qty,
                    BuildReservedHuSourceStatus(candidate),
                    index))
                .ToArray();
            if (options.Length == 0)
            {
                return true;
            }

            if (Math.Abs(state.BoundQty - requestedQty) <= QtyTolerance)
            {
                selectedHuCodes = options.Select(option => option.HuCode).ToArray();
                normalizedQty = options.Sum(option => Math.Max(0, option.Qty));
                return true;
            }

            var dialog = new CustomerReservedHuReductionWindow(
                string.IsNullOrWhiteSpace(line.ItemName) ? "Товар" : line.ItemName,
                oldQty,
                requestedQty,
                options)
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true)
            {
                ReloadCanonicalOrderStateAfterPersist(line.Id);
                return false;
            }

            normalizedQty = dialog.SelectedQty;
            selectedHuCodes = dialog.SelectedHuCodes;
            if (normalizedQty <= QtyTolerance)
            {
                MessageBox.Show(
                    "Количество строки не может быть 0. Удалите строку заказа.",
                    "Резерв HU",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                ReloadCanonicalOrderStateAfterPersist(line.Id);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Не удалось подготовить изменение резерва HU.{Environment.NewLine}{ex.Message}",
                "Резерв HU",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            ReloadCanonicalOrderStateAfterPersist(line.Id);
            return false;
        }
    }

    private static string BuildReservedHuSourceStatus(WpfHuReservationCandidateRow candidate)
    {
        var source = string.IsNullOrWhiteSpace(candidate.Source)
            ? "reserved_hu"
            : candidate.Source.Trim();
        return string.IsNullOrWhiteSpace(candidate.Note)
            ? source
            : $"{source}: {candidate.Note}";
    }

    private async Task<bool> TryPersistOrderLineQtyChangeAsync(
        long orderLineId,
        double oldQty,
        double newQty,
        IReadOnlyList<string>? selectedHuCodes = null)
    {
        if (!_orderId.HasValue
            || !TryGetHeaderValues(allowBlankOrderRef: true, out var orderRef, out var type, out var partnerId, out var dueDate, out var comment))
        {
            return false;
        }

        var line = _lines.FirstOrDefault(candidate => candidate.Id == orderLineId);
        if (line == null)
        {
            return false;
        }

        var huBefore = line.ProductionHuCodes;
        var payloadLines = OrderLineQtyPersistFlow.BuildLinesForPersist(_lines.ToList(), orderLineId, newQty);
        var payloadLine = payloadLines.First(candidate => candidate.Id == orderLineId);
        var logEntry = new OrderLineQtyEditLogEntry
        {
            OrderId = _orderId.Value,
            OrderLineId = orderLineId,
            OldQty = oldQty,
            NewQty = newQty,
            PayloadQty = payloadLine.QtyOrdered,
            HuCodesBefore = huBefore
        };

        _isQtyPersistInProgress = true;
        EditLineButton.IsEnabled = false;
        try
        {
            var result = await _services.WpfUpdateOrders.UpdateOrderAsync(
                    new WpfUpdateOrderContext(
                        _orderId.Value,
                        string.IsNullOrWhiteSpace(orderRef) ? null : orderRef,
                        type,
                        partnerId,
                        dueDate,
                        OrderStatus.InProgress,
                        comment,
                        payloadLines,
                        false,
                        selectedHuCodes == null
                            ? null
                            : new Dictionary<long, IReadOnlyList<string>>
                            {
                                [orderLineId] = selectedHuCodes
                            }))
                .ConfigureAwait(true);

            logEntry = logEntry with
            {
                PutStatus = result.IsSuccess ? 200 : (int)result.Kind
            };

            if (!result.IsSuccess)
            {
                _services.AppLogger.Info(OrderLineQtyPersistFlow.FormatQtyEditLogLine(logEntry));
                if (OrderLineEditPrevalidation.ShouldReloadLineMetricsAfterFailedPersist(false))
                {
                    ReloadCanonicalOrderStateAfterPersist(orderLineId);
                }

                var icon = result.Kind is WpfUpdateOrderResultKind.Timeout or WpfUpdateOrderResultKind.ServerUnavailable
                    ? MessageBoxImage.Error
                    : MessageBoxImage.Warning;
                MessageBox.Show(result.Message, "Заказы", MessageBoxButton.OK, icon);
                return false;
            }

            if (result.Response == null || result.Response.OrderId <= 0)
            {
                _services.AppLogger.Info(OrderLineQtyPersistFlow.FormatQtyEditLogLine(logEntry));
                MessageBox.Show("Сервер вернул неполный ответ при обновлении заказа.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            logEntry = logEntry with { ReloadStarted = true };
            _orderId = result.Response.OrderId;
            ReloadCanonicalOrderStateAfterPersist(orderLineId);
            logEntry = logEntry with
            {
                ReloadFinished = true,
                HuCodesAfter = _lines.FirstOrDefault(candidate => candidate.Id == orderLineId)?.ProductionHuCodes
            };
            _services.AppLogger.Info(OrderLineQtyPersistFlow.FormatQtyEditLogLine(logEntry));

            _hasUnsavedChanges = false;
            SaveStatusText.Text = "Сохранено";
            ForceOrderLinesGridRefresh();
            return true;
        }
        finally
        {
            _isQtyPersistInProgress = false;
            EditLineButton.IsEnabled = EnsureEditable(false);
        }
    }

    private static bool TryValidateLineQtyChange(
        OrderLineView line,
        double newQty,
        OrderType orderType,
        out string? validationMessage)
    {
        return OrderLineEditPrevalidation.TryValidateQtyChange(
            newQty,
            line,
            orderType,
            out validationMessage);
    }

    private async void DeleteLine_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureEditable())
        {
            return;
        }

        if (_selectedLine == null)
        {
            MessageBox.Show("Выберите строку.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var targetLine = ResolveEditableOrderLine(_selectedLine);
        if (targetLine == null)
        {
            MessageBox.Show("Строка уже отсутствует в заказе.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Information);
            ForceOrderLinesGridRefresh();
            return;
        }

        if (_orderId.HasValue
            && targetLine.Id > 0
            && GetSelectedOrderType() == OrderType.Customer)
        {
            await DeleteSavedCustomerLineViaServerAsync(targetLine).ConfigureAwait(true);
            return;
        }

        if (GetSelectedOrderType() == OrderType.Customer)
        {
            _huBinding.RemoveLine(targetLine);
        }

        _lines.Remove(targetLine);
        _automaticPricePreviews.Remove(targetLine);
        _selectedLine = null;
        MarkDirty();
        ForceOrderLinesGridRefresh();
        RefreshLineMetrics();
    }

    private async Task DeleteSavedCustomerLineViaServerAsync(OrderLineView targetLine)
    {
        if (!_orderId.HasValue
            || !TryGetHeaderValues(allowBlankOrderRef: false, out var orderRef, out var type, out var partnerId, out var dueDate, out var comment))
        {
            return;
        }

        var payloadLines = _lines
            .Where(line => line.Id != targetLine.Id)
            .ToList();
        var result = UpdateOrderViaServerRaw(_orderId.Value, orderRef, type, partnerId, dueDate, comment, payloadLines);
        if (result.IsSuccess)
        {
            if (result.Response == null || result.Response.OrderId <= 0)
            {
                MessageBox.Show("Сервер вернул неполный ответ при обновлении заказа.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _orderId = result.Response.OrderId;
            ReloadCanonicalOrderStateAfterPersist();
            OrderStateChanged?.Invoke(this, EventArgs.Empty);
            SaveStatusText.Text = "Сохранено";
            if (!string.IsNullOrWhiteSpace(result.Message))
            {
                MessageBox.Show(result.Message, "Заказы", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            return;
        }

        if (!string.Equals(result.ErrorCode, "ORDER_LINE_HAS_FILLED_PALLETS", StringComparison.OrdinalIgnoreCase))
        {
            if (OrderLineEditPrevalidation.ShouldReloadLineMetricsAfterFailedPersist(false))
            {
                TryRefreshPersistedOrderLineMetricsFromApi(type);
            }

            ShowUpdateOrderError(result);
            return;
        }

        var confirm = MessageBox.Show(
            "По строке уже есть выпущенные HU. Удалить строку из заказа и перевести эти паллеты в свободный складской остаток?",
            "Заказы",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        var release = await _services.WpfProductionPalletApi.TryReleaseProducedStockAsync(_orderId.Value, targetLine.Id)
            .ConfigureAwait(true);
        if (!release.IsSuccess)
        {
            MessageBox.Show(release.Message, "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        LoadOrder();
        OrderStateChanged?.Invoke(this, EventArgs.Empty);
        var huText = release.ReleasedHuCodes.Count == 0
            ? string.Empty
            : Environment.NewLine + "HU: " + string.Join(", ", release.ReleasedHuCodes);
        MessageBox.Show(
            $"Строка удалена. Освобождено паллет: {release.ReleasedPalletCount}, количество: {release.ReleasedQty.ToString("0.###", CultureInfo.CurrentCulture)}.{huText}",
            "Заказы",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private OrderLineView? ResolveEditableOrderLine(OrderLineView? selectedLine)
    {
        if (selectedLine == null)
        {
            return null;
        }

        if (selectedLine.Id > 0)
        {
            return _lines.FirstOrDefault(line => line.Id == selectedLine.Id);
        }

        return _lines.FirstOrDefault(line => ReferenceEquals(line, selectedLine));
    }

    private void OrderLinesGrid_KeyDown(object sender, KeyEventArgs e)
    {
        if (!DeleteKeyGesture.IsDeleteGesture(e) || !CanDeleteSelectedOrderLine())
        {
            return;
        }

        e.Handled = true;
        DeleteLine_Click(sender, new RoutedEventArgs());
    }

    private void MixedPalletCheckBox_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!EnsureEditable())
            {
                RestoreMixedPalletUiState();
                return;
            }

            if (sender is not System.Windows.Controls.CheckBox checkBox || TryGetLineFromGridContext(checkBox.DataContext, out var line) == false)
            {
                MessageBox.Show("Выберите строку.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Information);
                RestoreMixedPalletUiState();
                return;
            }

            if (!line.IsProductionPalletGroupEditable)
            {
                LoadOrder();
                MessageBox.Show("По этой строке уже есть активная паллета плана. Переназначение общего HU запрещено.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (checkBox.IsChecked == true)
            {
                if (line.MixedPalletGroupNumber < 1)
                {
                    line.MixedPalletGroupNumber = 1;
                }

                line.ProductionPalletGroup = ProductionPalletGroupHelper.Format(line.MixedPalletGroupNumber);
            }
            else
            {
                line.ProductionPalletGroup = null;
            }

            line.NotifyPresentationChanged();
            MarkDirty();
            RefreshOrderLinesGridPreservingSelection();
            UpdatePalletButtons();
        }
        catch (Exception ex)
        {
            _services.AppLogger.Error("Mixed pallet checkbox change failed", ex);
            RestoreMixedPalletUiState();
            MessageBox.Show(
                $"Не удалось изменить признак общего HU: {ex.Message}",
                "Заказы",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void MixedPalletGroupTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Length != 1 || e.Text[0] < '1' || e.Text[0] > '9';
    }

    private void MixedPalletGroupTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!EnsureEditable(false))
            {
                RestoreMixedPalletUiState();
                return;
            }

            if (sender is not System.Windows.Controls.TextBox textBox || TryGetLineFromGridContext(textBox.DataContext, out var line) == false)
            {
                RestoreMixedPalletUiState();
                return;
            }

            if (!line.IsProductionPalletGroupEditable)
            {
                RestoreMixedPalletUiState();
                return;
            }

            if (!line.IsMixedPalletLine)
            {
                return;
            }

            if (!int.TryParse(textBox.Text, out var groupNumber) || groupNumber < 1)
            {
                groupNumber = 1;
                line.MixedPalletGroupNumber = groupNumber;
                textBox.Text = groupNumber.ToString();
            }
            else
            {
                line.MixedPalletGroupNumber = groupNumber;
            }

            line.ProductionPalletGroup = ProductionPalletGroupHelper.Format(line.MixedPalletGroupNumber);
            line.NotifyPresentationChanged();
            MarkDirty();
            RefreshOrderLinesGridPreservingSelection();
        }
        catch (Exception ex)
        {
            _services.AppLogger.Error("Mixed pallet group change failed", ex);
            RestoreMixedPalletUiState();
            MessageBox.Show(
                $"Не удалось изменить группу общего HU: {ex.Message}",
                "Заказы",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void RestoreMixedPalletUiState()
    {
        try
        {
            OrderLinesGrid.CancelEdit(DataGridEditingUnit.Cell);
            RefreshOrderLinesGridPreservingSelection();
        }
        catch (Exception ex)
        {
            _services.AppLogger.Error("Restore mixed pallet UI state failed", ex);
        }
    }

    private void OrderLinesGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_isUiPreview || _suppressOrderLineSelectionChanged)
        {
            return;
        }

        _orderLineSelectionRestoreGeneration++;
        _selectedLine = GetSelectedOrderLine();
        UpdateSelectedOrderLineUi();
        if (!CaptureSelectedOrderLineId().HasValue)
        {
            Dispatcher.BeginInvoke(ApplyPendingLiveRefresh);
        }
    }

    private void UpdateSelectedOrderLineUi()
    {
        DeleteLineButton.IsEnabled = _selectedLine != null && EnsureEditable(false);
        EditLineButton.IsEnabled = _selectedLine != null && EnsureEditable(false);
        UpdateMarkingExportButton();
    }

    private void OrderLinesGrid_Sorting(object? sender, DataGridSortingEventArgs e)
    {
        var columnWidths = CaptureOrderLinesGridColumnWidths();
        var generation = ++_orderLinesGridSortingGeneration;
        _isOrderLinesGridSorting = true;
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (generation != _orderLinesGridSortingGeneration)
                {
                    return;
                }

                _orderLinesGridColumnWidthRestoreGeneration++;
                RestoreOrderLinesGridColumnWidths(columnWidths);
                _isOrderLinesGridSorting = false;
                Dispatcher.BeginInvoke(ApplyPendingLiveRefresh);
            }),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private OrderLineView? GetSelectedOrderLine()
    {
        return OrderLinesGrid.SelectedItem switch
        {
            CustomerOrderLinePresentation row => row.Line,
            OrderLineView line => line,
            _ => null
        };
    }

    private bool CanDeleteSelectedOrderLine()
    {
        return _selectedLine != null && DeleteLineButton.IsEnabled;
    }

    private static bool TryGetLineFromGridContext(object? dataContext, out OrderLineView line)
    {
        line = null!;
        switch (dataContext)
        {
            case CustomerOrderLinePresentation row:
                line = row.Line;
                return true;
            case OrderLineView direct:
                line = direct;
                return true;
            default:
                return false;
        }
    }

    private void OrderLinesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!TryResolveDoubleClickedOrderLine(e.OriginalSource as DependencyObject, out var gridItem, out var line)
            || !EnsureEditable(false))
        {
            return;
        }

        e.Handled = true;
        ApplySelectedOrderLine(gridItem, line);
        EditLine_Click(sender, new RoutedEventArgs());
    }

    private bool TryResolveDoubleClickedOrderLine(
        DependencyObject? source,
        out object gridItem,
        out OrderLineView line)
    {
        gridItem = null!;
        line = null!;
        for (var current = source; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Primitives.TextBoxBase
                or System.Windows.Controls.ComboBox
                or DatePicker
                or DataGridColumnHeader
                or DataGridRowHeader)
            {
                return false;
            }

            if (current is DataGridCell cell)
            {
                var cellRow = FindVisualAncestor<DataGridRow>(cell);
                return TryResolveOrderLineFromRow(cellRow, out gridItem, out line);
            }

            if (current is DataGridRow directRow)
            {
                return TryResolveOrderLineFromRow(directRow, out gridItem, out line);
            }

            if (ReferenceEquals(current, OrderLinesGrid))
            {
                return false;
            }
        }

        return false;
    }

    private bool TryResolveOrderLineFromRow(DataGridRow? row, out object gridItem, out OrderLineView line)
    {
        gridItem = null!;
        line = null!;
        if (row == null
            || !ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(row), OrderLinesGrid)
            || !TryGetLineFromGridContext(row.Item, out line))
        {
            return false;
        }

        gridItem = row.Item;
        return true;
    }

    private static T? FindVisualAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        for (var current = source; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T ancestor)
            {
                return ancestor;
            }
        }

        return null;
    }

    private void RefreshLineMetrics()
    {
        if (_lines.Count == 0)
        {
            UpdateCommercialSummary();
            return;
        }
        var type = GetSelectedOrderType();
        if (_orderId.HasValue && !_hasUnsavedChanges && TryRefreshPersistedOrderLineMetricsFromApi(type))
        {
            return;
        }

        var availableByItem = _services.WpfReadApi.TryGetItemAvailability(out var apiAvailability)
            ? apiAvailability
            : new Dictionary<long, double>();
        var processedByLine = new Dictionary<long, double>();
        var apiLinesById = new Dictionary<long, OrderLineView>();
        _commercialShipmentMetricsAvailable = !_orderId.HasValue || type == OrderType.Internal;

        if (_orderId.HasValue)
        {
            if (type == OrderType.Internal)
            {
                var receiptRemaining = _services.WpfReadApi.TryGetOrderReceiptRemaining(_orderId.Value, out var apiReceipt)
                    ? apiReceipt
                    : Array.Empty<OrderReceiptLine>();
                processedByLine = receiptRemaining.ToDictionary(line => line.OrderLineId, line => line.QtyReceived);
            }
            else
            {
                if (_services.WpfReadApi.TryGetOrderLines(_orderId.Value, out var apiLines))
                {
                    apiLinesById = apiLines.ToDictionary(line => line.Id, line => line);
                    processedByLine = apiLines.ToDictionary(line => line.Id, line => line.QtyShipped);
                    _commercialShipmentMetricsAvailable = _lines.All(line => line.Id <= 0 || processedByLine.ContainsKey(line.Id));
                }
            }
        }

        foreach (var line in _lines)
        {
            var available = availableByItem.TryGetValue(line.ItemId, out var availableQty) ? availableQty : 0;
            var processed = processedByLine.TryGetValue(line.Id, out var processedQty) ? processedQty : 0;
            var remaining = Math.Max(0, line.QtyOrdered - processed);

            line.QtyAvailable = available;
            line.QtyProduced = type == OrderType.Internal ? processed : 0;
            line.QtyShipped = processed;
            line.QtyRemaining = remaining;

            if (type == OrderType.Internal)
            {
                line.CanShipNow = 0;
                line.Shortage = 0;
                continue;
            }

            if (apiLinesById.TryGetValue(line.Id, out var apiLine)
                && Math.Abs(apiLine.QtyOrdered - line.QtyOrdered) <= 0.000001)
            {
                OrderLineCanonicalPresentation.ApplyPersistedLine(line, apiLine, type);
                continue;
            }

            var availableForShip = Math.Max(0, available);
            line.CanShipNow = Math.Min(remaining, availableForShip);
            line.Shortage = Math.Max(0, remaining - availableForShip);
        }

        UpdateEmptyState();
        RefreshOrderLinesGridPreservingSelection();
        UpdateMarkingExportButton();
        SyncHuBindingLines();
        UpdateCommercialSummary();
    }

    private bool TryRefreshPersistedOrderLineMetricsFromApi(OrderType type)
    {
        if (!_orderId.HasValue || !_services.WpfReadApi.TryGetOrderLines(_orderId.Value, out var apiLines))
        {
            _commercialShipmentMetricsAvailable = false;
            UpdateCommercialSummary();
            return false;
        }

        var metricsByLine = apiLines.ToDictionary(line => line.Id, line => line);
        foreach (var line in _lines)
        {
            if (!metricsByLine.TryGetValue(line.Id, out var persisted))
            {
                _commercialShipmentMetricsAvailable = false;
                UpdateCommercialSummary();
                return false;
            }

            OrderLineCanonicalPresentation.ApplyPersistedLine(line, persisted, type);
            if (!_hasUnsavedChanges)
            {
                line.UnitPriceGross = persisted.UnitPriceGross;
            }
        }

        if (_order != null)
        {
            _productionPalletHuLocked = HasPrintedOrFilledProductionPallets(_order.Id);
        }

        RefreshProductionPalletGroupEditability();
        UpdateEmptyState();
        RefreshOrderLinesGridPreservingSelection();
        UpdatePalletButtons();
        SyncHuBindingLines();
        _commercialShipmentMetricsAvailable = true;
        UpdateCommercialSummary();
        return true;
    }

    private decimal? GetAutomaticPricePreview(OrderLineView line) =>
        _automaticPricePreviews.TryGetValue(line, out var price) ? price : null;

    private void UpdateCommercialSummary()
    {
        var type = GetSelectedOrderType();
        OrderCommercialSummaryGroup.Visibility = type == OrderType.Customer ? Visibility.Visible : Visibility.Collapsed;
        if (type != OrderType.Customer)
        {
            return;
        }

        var summary = _orderLinesLoaded && _commercialShipmentMetricsAvailable
            ? OrderCommercialSummary.Calculate(type, _order?.Status ?? OrderStatus.Draft, _lines, GetAutomaticPricePreview)
            : null;
        if (summary == null)
        {
            OrderTotalGrossText.Text = OrderShippedGrossText.Text = OrderRemainingGrossText.Text = "—";
            OrderCommercialSummaryNote.Text = _orderLinesLoaded && _commercialShipmentMetricsAvailable
                ? "Не удалось рассчитать стоимость заказа."
                : "Не удалось получить актуальные строки или количество отгрузки.";
            OrderCommercialSummaryNote.Visibility = Visibility.Visible;
            return;
        }

        var culture = CultureInfo.GetCultureInfo("ru-RU");
        OrderTotalGrossText.Text = summary.Total.Format(culture);
        OrderShippedGrossText.Text = summary.Shipped.Format(culture);
        OrderRemainingGrossText.Text = summary.Remaining.Format(culture);
        var notes = new List<string>();
        if (summary.Total.MissingPriceLines > 0)
        {
            notes.Add($"Неполный итог: без цены строк — {summary.Total.MissingPriceLines}. Учтены только известные цены.");
        }
        if (summary.HasAutomaticPreview)
        {
            notes.Add("Автоматические цены новых строк предварительные до сохранения заказа.");
        }
        OrderCommercialSummaryNote.Text = string.Join(" ", notes);
        OrderCommercialSummaryNote.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateEmptyState()
    {
        OrderLinesEmptyText.Visibility = _lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool EnsureEditable(bool showMessage = true)
    {
        if (_isUiPreview) return false;

        if (_order != null && _order.Status is OrderStatus.Shipped or OrderStatus.Cancelled or OrderStatus.Merged)
        {
            if (showMessage)
            {
                var message = _order.Status == OrderStatus.Merged
                    ? "Заказ объединён с другим заказом. Выпуск по нему не требуется."
                    : $"{OrderStatusMapper.StatusToDisplayName(_order.Status, _order.Type)} заказ нельзя редактировать.";
                MessageBox.Show(message, "Заказы", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return false;
        }

        return true;
    }

    private bool EnsurePalletPlanningReady()
    {
        if (_order != null && _order.Status is OrderStatus.Shipped or OrderStatus.Cancelled or OrderStatus.Merged)
        {
            var message = _order.Status == OrderStatus.Merged
                ? "Заказ объединён с другим заказом. Выпуск по нему не требуется."
                : $"{OrderStatusMapper.StatusToDisplayName(_order.Status, _order.Type)} заказ недоступен для подготовки паллет.";
            MessageBox.Show(message, "Паллеты", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        return true;
    }

    private bool EnsurePalletPrintReady()
    {
        if (_order != null && _order.Status is OrderStatus.Cancelled)
        {
            MessageBox.Show(
                $"{OrderStatusMapper.StatusToDisplayName(_order.Status, _order.Type)} заказ недоступен для печати паллетных этикеток.",
                "Паллеты",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return false;
        }

        return true;
    }

    private Task<bool> EnsureSavedForPalletActionAsync()
    {
        if (!_orderId.HasValue || _hasUnsavedChanges)
        {
            return Task.FromResult(TrySaveOrder(showFeedback: false));
        }

        return Task.FromResult(true);
    }

    private void SetEditingEnabled(bool enabled)
    {
        OrderRefBox.IsEnabled = false;
        DueDatePicker.IsEnabled = enabled;
        CommentBox.IsEnabled = enabled;
        AddItemButton.IsEnabled = enabled;
        EditLineButton.IsEnabled = enabled && _selectedLine != null;
        DeleteLineButton.IsEnabled = enabled && _selectedLine != null;
        SaveButton.IsEnabled = enabled;
        UpdateMarkingExportButton();
        UpdatePalletButtons();
        UpdateTypeUi();
        ApplyPartialOutboundPermissionState();
    }

    private void UpdateMarkingExportButton()
    {
        if (!IsInitialized)
        {
            return;
        }

        ExportMarkingButton.IsEnabled = OrderMarkingExportUiPolicy.CanExport(_order, _lines.ToList());
    }

    private void UpdatePalletButtons()
    {
        if (!IsInitialized)
        {
            return;
        }

        var canPlan = _orderId.HasValue && _order?.Status is not (OrderStatus.Shipped or OrderStatus.Cancelled or OrderStatus.Merged);
        var canPrint = _orderId.HasValue && _order?.Status is not (OrderStatus.Cancelled or OrderStatus.Merged);
        if (_liveRefreshInProgress)
        {
            PlanPalletsButton.IsEnabled = canPlan;
            PrintPalletLabelsButton.IsEnabled = canPrint;
            return;
        }

        var canDeletePlan = _orderId.HasValue
                            && _order?.Status is not (OrderStatus.Cancelled or OrderStatus.Merged)
                            && (_order?.Status != OrderStatus.Shipped || _order.Type == OrderType.Internal)
                            && HasOpenProductionPalletPlan(_orderId.Value);
        PlanPalletsButton.IsEnabled = canPlan;
        PrintPalletLabelsButton.IsEnabled = canPrint;
        DeletePalletPlanButton.IsEnabled = canDeletePlan;
        OpenProductionReceiptButton.IsEnabled = _orderId.HasValue && CanOpenProductionReceipt(_orderId.Value);
        RefreshProductionPalletGroupEditability();
        OrderLinesGrid.Tag = EnsureEditable(false);
    }

    private void RefreshProductionPalletGroupEditability()
    {
        var blockedLineIds = _orderId.HasValue
            ? GetOrderLineIdsWithActiveProductionPallets(_orderId.Value)
            : new HashSet<long>();
        ProductionPalletGroupEditability.Apply(_lines, blockedLineIds, EnsureEditable(false));
    }

    private void OpenProductionReceipt_Click(object sender, RoutedEventArgs e)
    {
        if (!_orderId.HasValue)
        {
            return;
        }

        if (_order?.Type == OrderType.Customer
            && !CustomerOutboundBoundHuService.HasReceiptProductionNeed(_services.DataStore, _orderId.Value))
        {
            MessageBox.Show(
                "Выпуск не требуется: заказ уже покрыт привязанными HU/остатками.",
                "Заказы",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var productionReceipts = GetProductionReceiptsForOrder(_orderId.Value);
        var docToOpen = ResolveProductionReceiptToOpen(productionReceipts, _order?.Type);
        if (docToOpen == null)
        {
            MessageBox.Show(
                _order?.Type == OrderType.Customer
                    ? "Выпуск не требуется: заказ уже покрыт привязанными HU/остатками."
                    : "Черновик выпуска для этого заказа не найден.",
                "Заказы",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        try
        {
            var window = new OperationDetailsWindow(_services, docToOpen.Id)
            {
                Owner = this
            };
            window.ShowDialog();
            LoadOrder();
        }
        catch (Exception ex)
        {
            _services.AppLogger.Error($"Open production receipt failed for order_id={_orderId.Value}, doc_id={docToOpen.Id}", ex);
            MessageBox.Show(
                "Не удалось открыть выпуск. Подробности записаны в лог.",
                "Заказы",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private bool CanOpenProductionReceipt(long orderId)
    {
        if (_order?.Type == OrderType.Customer)
        {
            return CustomerOutboundBoundHuService.HasReceiptProductionNeed(_services.DataStore, orderId);
        }

        return GetProductionReceiptsForOrder(orderId).Count > 0;
    }

    private Doc? ResolveProductionReceiptToOpen(IReadOnlyList<Doc> productionReceipts, OrderType? orderType)
    {
        if (orderType == OrderType.Customer)
        {
            var draftWithContent = productionReceipts
                .Where(doc => doc.Status == DocStatus.Draft)
                .Where(doc => _services.DataStore.GetDocLines(doc.Id).Count > 0
                              || _services.DataStore.HasProductionPallets(doc.Id))
                .OrderByDescending(doc => doc.CreatedAt)
                .ThenByDescending(doc => doc.Id)
                .FirstOrDefault();
            if (draftWithContent != null)
            {
                return draftWithContent;
            }

            return productionReceipts
                .Where(doc => doc.Status == DocStatus.Draft)
                .OrderByDescending(doc => doc.CreatedAt)
                .ThenByDescending(doc => doc.Id)
                .FirstOrDefault();
        }

        var draft = productionReceipts
            .Where(doc => doc.Status == DocStatus.Draft)
            .OrderByDescending(doc => doc.CreatedAt)
            .ThenByDescending(doc => doc.Id)
            .FirstOrDefault();
        if (draft != null)
        {
            return draft;
        }

        return productionReceipts
            .Where(doc => doc.Status == DocStatus.Closed)
            .OrderByDescending(doc => doc.ClosedAt ?? doc.CreatedAt)
            .ThenByDescending(doc => doc.Id)
            .FirstOrDefault();
    }

    private IReadOnlyList<Doc> GetProductionReceiptsForOrder(long orderId)
    {
        try
        {
            return _services.DataStore.GetDocsByOrder(orderId)
                .Where(doc => doc.Type == DocType.ProductionReceipt)
                .ToList();
        }
        catch (Exception ex)
        {
            _services.AppLogger.Error($"Load production receipts for order_id={orderId} failed", ex);
            return Array.Empty<Doc>();
        }
    }

    private bool HasMarkableLines()
    {
        return _lines.Any(line => !string.IsNullOrWhiteSpace(line.Gtin));
    }

    private bool HasOpenProductionPalletPlan(long orderId)
    {
        try
        {
            return _services.DataStore.GetDocsByOrder(orderId)
                .Any(doc => doc.Type == DocType.ProductionReceipt
                            && doc.Status != DocStatus.Closed
                            && _services.DataStore.HasProductionPallets(doc.Id));
        }
        catch
        {
            return false;
        }
    }

    private HashSet<long> GetOrderLineIdsWithActiveProductionPallets(long orderId)
    {
        try
        {
            return _services.DataStore.GetDocsByOrder(orderId)
                .Where(doc => doc.Type == DocType.ProductionReceipt)
                .SelectMany(doc => _services.DataStore.GetProductionPalletsByDoc(doc.Id))
                .Where(pallet => IsActiveProductionPalletStatus(pallet.Status))
                .SelectMany(GetProductionPalletOrderLineIds)
                .Where(id => id > 0)
                .ToHashSet();
        }
        catch (Exception ex)
        {
            _services.AppLogger.Error($"Load active production pallet line locks for order_id={orderId} failed", ex);
            return new HashSet<long>();
        }
    }

    private static IEnumerable<long> GetProductionPalletOrderLineIds(ProductionPallet pallet)
    {
        if (pallet.Lines.Count > 0)
        {
            foreach (var line in pallet.Lines)
            {
                if (line.OrderLineId.HasValue)
                {
                    yield return line.OrderLineId.Value;
                }
            }

            yield break;
        }

        if (pallet.OrderLineId.HasValue)
        {
            yield return pallet.OrderLineId.Value;
        }
    }

    private static bool IsActiveProductionPalletStatus(string status)
    {
        return string.Equals(status, ProductionPalletStatus.Planned, StringComparison.OrdinalIgnoreCase)
               || string.Equals(status, ProductionPalletStatus.Printed, StringComparison.OrdinalIgnoreCase)
               || string.Equals(status, ProductionPalletStatus.Filled, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyProductionHuCodesFromStore(long orderId)
    {
        try
        {
            var huByLine = ProductionOrderLineHuCodes.BuildByOrder(_services.DataStore, orderId);
            var productionDisplayByLine = ProductionOrderLineHuCodes.BuildProductionDisplayByOrder(_services.DataStore, orderId);

            foreach (var line in _lines)
            {
                productionDisplayByLine.TryGetValue(line.Id, out var displayEntries);
                line.ProductionHuDisplayEntries = displayEntries ?? Array.Empty<OrderLineHuDisplayEntry>();

                if (!huByLine.TryGetValue(line.Id, out var codes) || codes.Length == 0)
                {
                    line.ProductionHuCodes = string.Empty;
                    continue;
                }

                var display = OrderLineCanonicalPresentation.ResolveProductionHuCodesDisplay(null, codes);
                if (!string.Equals(line.ProductionHuCodes, display, StringComparison.Ordinal))
                {
                    line.ProductionHuCodes = display;
                }
            }
        }
        catch (Exception ex)
        {
            _services.AppLogger.Error($"Apply production HU codes for order_id={orderId} failed", ex);
        }
    }

    private bool HasPrintedProductionPallets(long orderId)
    {
        try
        {
            return _services.DataStore.GetDocsByOrder(orderId)
                .Where(doc => doc.Type == DocType.ProductionReceipt && doc.Status != DocStatus.Closed)
                .SelectMany(doc => _services.DataStore.GetProductionPalletsByDoc(doc.Id))
                .Any(pallet =>
                    !string.Equals(pallet.Status, ProductionPalletStatus.Cancelled, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(pallet.Status, ProductionPalletStatus.Printed, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private bool HasPrintedOrFilledProductionPallets(long orderId)
    {
        try
        {
            return _services.DataStore.GetDocsByOrder(orderId)
                .Where(doc => doc.Type == DocType.ProductionReceipt)
                .SelectMany(doc => _services.DataStore.GetProductionPalletsByDoc(doc.Id))
                .Any(pallet =>
                    !string.Equals(pallet.Status, ProductionPalletStatus.Cancelled, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(pallet.Status, ProductionPalletStatus.Planned, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private void UpdateTypeUi()
    {
        var type = GetSelectedOrderType();
        var canEdit = _order?.Status is not (OrderStatus.Shipped or OrderStatus.Cancelled or OrderStatus.Merged);

        TypeCombo.IsEnabled = canEdit;
        PartnerCombo.IsEnabled = canEdit && type == OrderType.Customer && !_lines.Any();

        if (type == OrderType.Internal)
        {
            if (PartnerCombo.SelectedItem != null)
            {
                PartnerCombo.SelectedItem = null;
            }
            if (!string.IsNullOrWhiteSpace(PartnerCombo.Text))
            {
                PartnerCombo.Text = string.Empty;
            }
        }

        OrderTypeHintText.Text = type == OrderType.Internal
            ? "Внутренний заказ на выпуск. Контрагент не нужен, закрывается по проведенным PRD."
            : "Клиентский заказ. Закрывается по проведенным отгрузкам OUT.";

        ProcessedQtyColumn.Header = type == OrderType.Internal ? "Выпущено" : "Отгружено";
        ProcessedQtyColumn.Binding = new System.Windows.Data.Binding(type == OrderType.Internal ? nameof(OrderLineView.QtyProduced) : nameof(OrderLineView.QtyShipped));
        AvailableQtyColumn.Header = type == OrderType.Internal ? "В наличии ГП" : "В наличии";
        CanShipNowColumn.Visibility = type == OrderType.Internal ? Visibility.Collapsed : Visibility.Visible;
        ShortageColumn.Visibility = type == OrderType.Internal ? Visibility.Collapsed : Visibility.Visible;

        var isCustomer = type == OrderType.Customer;
        ApplyPartialOutboundPermissionState();
        SetOrderLinesGridItemsSourcePreservingSelection();
        HuBoundColumn.Visibility = Visibility.Visible;
        UnitPriceGrossColumn.Visibility = isCustomer ? Visibility.Visible : Visibility.Collapsed;
        VatRateColumn.Visibility = isCustomer ? Visibility.Visible : Visibility.Collapsed;
        OrderCommercialSummaryGroup.Visibility = isCustomer ? Visibility.Visible : Visibility.Collapsed;
        if (isCustomer)
        {
            SyncHuBindingLines();
        }
    }

    private OrderType GetSelectedOrderType()
    {
        return (TypeCombo.SelectedItem as OrderTypeOption)?.Type
               ?? _order?.Type
               ?? OrderType.Customer;
    }

    private bool TryGetSelectedCustomerPartner(out Partner partner)
    {
        partner = FindPartnerByQuery(PartnerCombo.Text)
                  ?? PartnerCombo.SelectedItem as Partner
                  ?? null!;
        return partner != null && !IsSupplierPartner(partner.Id);
    }

    private static string? GetPriceSourceDisplay(SalePriceSource? source) =>
        source switch
        {
            SalePriceSource.PartnerItem => "индивидуальная цена",
            SalePriceSource.ItemDefault => "базовая цена товара",
            _ => null
        };

    private void OrderHeaderChanged(object? sender, RoutedEventArgs e)
    {
        MarkDirty();
    }

    private void TypeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_order == null)
        {
            SetOrderStatusPresentation(
                OrderStatusMapper.StatusToString(OrderStatus.Draft),
                OrderStatusMapper.StatusToDisplayName(OrderStatus.Draft, GetSelectedOrderType()));
        }
        else
        {
            SetOrderStatusPresentation(_order.OperatorStatusPresentation);
        }
        if (GetSelectedOrderType() == OrderType.Internal)
        {
            _automaticPricePreviews.Clear();
        }
        UpdateTypeUi();
        RefreshLineMetrics();
        MarkDirty();
    }

    private void SetOrderStatusPresentation(string code, string label)
    {
        OrderStatusBadge.Tag = code;
        OrderStatusText.Text = label;
    }

    private void SetOrderStatusPresentation(OrderOperatorStatusPresentation? presentation)
    {
        var isComplete = !string.IsNullOrWhiteSpace(presentation?.Code)
                         && !string.IsNullOrWhiteSpace(presentation.Label);
        SetOrderStatusPresentation(
            isComplete ? presentation!.Code : "UNKNOWN",
            isComplete ? presentation!.Label : "Неизвестно");
    }

    private void ApplyPartialOutboundPermissionState()
    {
        if (!IsInitialized || AllowPartialOutboundCheckBox == null)
        {
            return;
        }

        var isCustomer = GetSelectedOrderType() == OrderType.Customer
                         && _canonicalPartialOutboundIsCustomer;
        var status = _canonicalPartialOutboundStatus;
        var isActiveSaved = _orderId.HasValue && status is OrderStatus.InProgress or OrderStatus.Accepted;
        var isTerminal = status is OrderStatus.Shipped or OrderStatus.Cancelled or OrderStatus.Merged;
        _suppressPartialOutboundPermissionChange = true;
        try
        {
            AllowPartialOutboundCheckBox.Visibility = isCustomer ? Visibility.Visible : Visibility.Collapsed;
            AllowPartialOutboundCheckBox.IsChecked = isCustomer && isActiveSaved && !isTerminal
                ? _canonicalPartialOutboundPermission
                : false;
            AllowPartialOutboundCheckBox.IsEnabled = isCustomer && isActiveSaved && !_partialOutboundPermissionInFlight;
        }
        finally
        {
            _suppressPartialOutboundPermissionChange = false;
        }
    }

    private async void AllowPartialOutboundCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressPartialOutboundPermissionChange || _partialOutboundPermissionInFlight || !_orderId.HasValue)
        {
            ApplyPartialOutboundPermissionState();
            return;
        }

        var requested = AllowPartialOutboundCheckBox.IsChecked == true;
        if (requested)
        {
            var confirmation = MessageBox.Show(
                "В TSD станут доступны только фактически готовые к отгрузке HU. Заказ не станет полностью готовым.",
                "Частичная отгрузка",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirmation != MessageBoxResult.Yes)
            {
                ApplyPartialOutboundPermissionState();
                return;
            }
        }

        _partialOutboundPermissionInFlight = true;
        ApplyPartialOutboundPermissionState();
        try
        {
            var result = await _services.WpfOrderPartialOutboundPermissions
                .SetAsync(_orderId.Value, requested)
                .ConfigureAwait(true);
            var canonicalApplied = false;
            if (result.Response?.TryGetCanonicalState(out var canonicalStatus, out var canonicalPermission) == true)
            {
                _canonicalPartialOutboundStatus = canonicalStatus;
                _canonicalPartialOutboundIsCustomer = !string.Equals(
                    result.ErrorCode,
                    "ORDER_PARTIAL_OUTBOUND_NOT_CUSTOMER",
                    StringComparison.OrdinalIgnoreCase);
                _canonicalPartialOutboundPermission = _canonicalPartialOutboundIsCustomer
                    && canonicalStatus is OrderStatus.InProgress or OrderStatus.Accepted
                    && canonicalPermission;
                canonicalApplied = true;
            }

            if (!result.IsSuccess)
            {
                if (canonicalApplied)
                {
                    OrderStateChanged?.Invoke(this, EventArgs.Empty);
                }
                MessageBox.Show(result.Message, "Частичная отгрузка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!canonicalApplied)
            {
                MessageBox.Show(
                    "Сервер не вернул canonical состояние разрешения.",
                    "Частичная отгрузка",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            OrderStateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _partialOutboundPermissionInFlight = false;
            ApplyPartialOutboundPermissionState();
        }
    }

    private void BeginLoad()
    {
        _isLoading = true;
        _huBinding.BeginLoad();
    }

    private void EndLoad()
    {
        var wasInitialLoad = !_hasCompletedInitialLoad;
        _isLoading = false;
        _hasCompletedInitialLoad = true;
        _hasUnsavedChanges = false;
        if (wasInitialLoad)
        {
            _liveRefreshPending = false;
            return;
        }

        if (_liveRefreshPending && !_liveRefreshInProgress)
        {
            Dispatcher.BeginInvoke(ApplyPendingLiveRefresh);
        }
    }

    private void MarkDirty()
    {
        if (_isLoading)
        {
            return;
        }

        _hasUnsavedChanges = true;
        SaveStatusText.Text = string.Empty;
    }

    private bool TryGetHeaderValues(bool allowBlankOrderRef, out string orderRef, out OrderType type, out long? partnerId, out DateTime? dueDate, out string? comment)
    {
        orderRef = OrderRefBox.Text ?? string.Empty;
        type = GetSelectedOrderType();
        partnerId = null;
        dueDate = DueDatePicker.SelectedDate;
        comment = CommentBox.Text;

        if (!allowBlankOrderRef && string.IsNullOrWhiteSpace(orderRef))
        {
            MessageBox.Show("Введите номер заказа.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (type == OrderType.Customer)
        {
            var partner = FindPartnerByQuery(PartnerCombo.Text)
                          ?? (string.IsNullOrWhiteSpace(PartnerCombo.Text) ? PartnerCombo.SelectedItem as Partner : null);
            if (partner == null)
            {
                if (_order?.PartnerId is long existingPartnerId && IsSupplierPartner(existingPartnerId))
                {
                    MessageBox.Show("В заказе нельзя выбрать контрагента со статусом \"Поставщик\".", "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return false;
                }

                MessageBox.Show("Выберите контрагента.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            PartnerCombo.SelectedItem = partner;

            if (IsSupplierPartner(partner.Id))
            {
                MessageBox.Show("В заказе нельзя выбрать контрагента со статусом \"Поставщик\".", "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            partnerId = partner.Id;
        }

        return true;
    }

    private Partner? FindPartnerByQuery(string? query)
    {
        var normalized = (query ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        var matches = _partners
            .Concat(_partnersAll)
            .GroupBy(partner => partner.Id)
            .Select(group => group.First())
            .Where(partner => string.Equals(partner.DisplayName, normalized, StringComparison.OrdinalIgnoreCase)
                              || string.Equals(partner.Name, normalized, StringComparison.OrdinalIgnoreCase)
                              || string.Equals(partner.Code, normalized, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static string NormalizePartnerSearch(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Trim().ToLowerInvariant();
    }

    private static bool PartnerMatchesSearch(Partner partner, string normalizedQuery)
    {
        if (string.IsNullOrWhiteSpace(normalizedQuery))
        {
            return true;
        }

        return ContainsPartnerText(partner.DisplayName, normalizedQuery)
               || ContainsPartnerText(partner.Name, normalizedQuery)
               || ContainsPartnerText(partner.Code, normalizedQuery);
    }

    private static bool ContainsPartnerText(string? value, string normalizedQuery)
    {
        return !string.IsNullOrWhiteSpace(value)
               && value.Trim().ToLowerInvariant().Contains(normalizedQuery, StringComparison.Ordinal);
    }

    private static void RestoreComboText(System.Windows.Controls.ComboBox comboBox, string text)
    {
        comboBox.Dispatcher.BeginInvoke(() =>
        {
            if (comboBox.Template.FindName("PART_EditableTextBox", comboBox) is System.Windows.Controls.TextBox textBox)
            {
                if (!string.Equals(textBox.Text, text, StringComparison.Ordinal))
                {
                    textBox.Text = text;
                }

                textBox.CaretIndex = textBox.Text.Length;
            }
        });
    }

    private bool IsSupplierPartner(long partnerId)
    {
        if (_services.WpfPartnerApi.TryGetPartners(out var apiPartners))
        {
            return apiPartners.FirstOrDefault(entry => entry.Partner.Id == partnerId)?.Status == PartnerStatus.Supplier;
        }

        return false;
    }

    private bool TryValidateOrderRefUnique(string orderRef)
    {
        var normalized = orderRef.Trim();
        var orders = _services.WpfReadApi.TryGetOrdersPage(
            includeInternal: true,
            search: normalized,
            limit: 50,
            offset: 0,
            includeCancelledMerged: true,
            out var apiOrders)
            ? apiOrders
            : Array.Empty<Order>();
        var duplicate = orders
            .FirstOrDefault(order => string.Equals(order.OrderRef, normalized, StringComparison.OrdinalIgnoreCase)
                                     && (!_orderId.HasValue || order.Id != _orderId.Value));
        if (duplicate == null)
        {
            return true;
        }

        MessageBox.Show($"Заказ с номером {normalized} уже существует. Продолжить нельзя.", "Заказы", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (!TryConfirmClose())
        {
            return;
        }

        _allowCloseWithoutPrompt = true;
        Close();
    }

    private void OrderDetailsWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_saveInProgress && !_allowCloseWithoutPrompt)
        {
            e.Cancel = true;
            return;
        }

        if (_allowCloseWithoutPrompt)
        {
            return;
        }

        if (!TryConfirmClose())
        {
            e.Cancel = true;
        }
    }

    private bool TryConfirmClose()
    {
        if (!_hasUnsavedChanges)
        {
            return true;
        }

        var result = MessageBox.Show("Сохранить изменения?", "Заказы", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (result == MessageBoxResult.Cancel)
        {
            return false;
        }

        if (result == MessageBoxResult.No)
        {
            return true;
        }

        return TrySaveOrder(showFeedback: true);
    }

    private static string FormatQty(double value)
    {
        return value.ToString("0.###", CultureInfo.CurrentCulture);
    }

    private static string ResolveDefaultUomCode(Item item, IReadOnlyList<ItemPackaging> packagings)
    {
        if (item.DefaultPackagingId.HasValue)
        {
            var packaging = packagings.FirstOrDefault(p => p.Id == item.DefaultPackagingId.Value);
            if (packaging != null)
            {
                return packaging.Code;
            }
        }

        return "BASE";
    }

    private sealed class OrderTypeOption
    {
        public OrderTypeOption(OrderType type, string name)
        {
            Type = type;
            Name = name;
        }

        public OrderType Type { get; }
        public string Name { get; }
    }

}
