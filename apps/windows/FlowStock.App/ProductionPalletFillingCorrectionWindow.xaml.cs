using System.ComponentModel;
using System.Windows;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfTextChangedEventArgs = System.Windows.Controls.TextChangedEventArgs;

namespace FlowStock.App;

public partial class ProductionPalletFillingCorrectionWindow : Window
{
    private const int SearchLimit = 50;
    private readonly AppServices _services;
    private readonly HuCorrectionSession _session = new();
    private CancellationTokenSource? _searchCancellation;
    private bool _suppressHuInput;
    private bool _busy;
    private long? _sourcePrdDocId;
    private long? _corDocId;
    private long? _replacementPrdDocId;

    public ProductionPalletFillingCorrectionWindow(AppServices services)
    {
        InitializeComponent();
        _services = services;
        HuCombo.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new System.Windows.Controls.TextChangedEventHandler(HuInput_TextChanged));
        HuCombo.SelectionChanged += HuCombo_SelectionChanged;
        HuCombo.Focus();
        UpdateControls();
    }

    private void HuInput_TextChanged(object sender, WpfTextChangedEventArgs e)
    {
        if (_suppressHuInput || _busy || _session.Pending != null || e.OriginalSource is not WpfTextBox editor)
            return;

        if (_session.ChangeHu(editor.Text))
            ClearPresentation();

        if (HuCombo.SelectedItem is string code &&
            HuCorrectionSession.NormalizeHu(code) == _session.HuCode)
        {
            CancelSearch();
            SearchStatusText.Text = string.Empty;
            return;
        }

        QueueSearch(editor.Text);
    }

    private void HuCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressHuInput || _busy || _session.Pending != null || HuCombo.SelectedItem is not string code)
            return;

        if (_session.ChangeHu(code))
            ClearPresentation();
        CancelSearch();
        SearchStatusText.Text = string.Empty;
    }

    private void HuCombo_DropDownOpened(object sender, EventArgs e)
    {
        if (!_suppressHuInput && !_busy && _session.Pending == null && _searchCancellation == null)
            QueueSearch(HuCombo.Text);
    }

    private async void QueueSearch(string? query)
    {
        CancelSearch();
        var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        var token = cancellation.Token;
        SearchStatusText.Text = "Поиск HU…";
        try
        {
            // Дать ComboBox завершить обработку собственного TextChanged до обновления ItemsSource.
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (HuCorrectionSession.NormalizeHu(query) != HuCorrectionSession.NormalizeHu(HuCombo.Text))
                return;
            SetSuggestions(Array.Empty<string>());
            await Task.Delay(250, token);
            var matches = await _services.WpfHuApi.TrySearchHuCodesAsync(query, SearchLimit, token);
            if (token.IsCancellationRequested || _searchCancellation != cancellation || _busy ||
                _session.Pending != null ||
                HuCorrectionSession.NormalizeHu(query) != HuCorrectionSession.NormalizeHu(HuCombo.Text))
                return;

            SetSuggestions(matches ?? Array.Empty<string>(), matches?.Count > 0 && HuCombo.IsKeyboardFocusWithin);
            SearchStatusText.Text = matches == null
                ? "Не удалось загрузить подсказки. Можно ввести полный HU вручную."
                : matches.Count == 0 ? "Совпадений нет." : string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Отменённый поисковый запрос не меняет UI.
        }
        finally
        {
            if (_searchCancellation == cancellation)
                _searchCancellation = null;
            cancellation.Dispose();
        }
    }

    internal void SetSuggestions(IReadOnlyList<string> suggestions, bool openDropDown = false)
    {
        var text = HuCombo.Text ?? string.Empty;
        var editor = HuCombo.Template.FindName("PART_EditableTextBox", HuCombo) as WpfTextBox;
        var selectionStart = editor?.SelectionStart ?? text.Length;
        var selectionLength = editor?.SelectionLength ?? 0;
        _suppressHuInput = true;
        try
        {
            HuCombo.ItemsSource = suggestions;
            HuCombo.SelectedIndex = -1;
            HuCombo.Text = text;
            if (openDropDown)
                HuCombo.IsDropDownOpen = true;
            if (editor != null)
            {
                editor.Text = text;
                // WPF выделяет весь запрос при раскрытии editable ComboBox.
                editor.Select(selectionStart, selectionLength);
            }
        }
        finally
        {
            _suppressHuInput = false;
        }
    }

    private void CancelSearch()
    {
        var cancellation = _searchCancellation;
        _searchCancellation = null;
        cancellation?.Cancel();
    }

    private bool SynchronizeHu()
    {
        if (!_session.ChangeHu(HuCombo.Text))
            return false;
        ClearPresentation();
        return true;
    }

    private void ClearPresentation()
    {
        ActionText.Text = string.Empty;
        SourceText.Text = string.Empty;
        LedgerText.Text = string.Empty;
        BlockersText.Text = string.Empty;
        ComponentsGrid.ItemsSource = null;
        HistoryGrid.ItemsSource = null;
        SetDocumentLinks(null, null, null);
        UpdateControls();
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _session.Pending != null)
            return;

        SynchronizeHu();
        if (_session.HuCode.Length == 0)
        {
            MessageBox.Show("Укажите HU.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _session.ClearPreview();
        ClearPresentation();
        var hu = _session.HuCode;
        SetBusy(true);
        try
        {
            var preview = await _services.WpfProductionPalletApi.TryGetFillingCorrectionPreviewAsync(hu);
            if (!_session.AcceptPreview(hu, preview))
            {
                MessageBox.Show(preview.IsSuccess ? "Сервер вернул preview другой HU." : preview.Message,
                    Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ActionText.Text = preview.Action switch
            {
                "CORRECT_FILLED" => "Действие: CORRECT_FILLED — COR + replacement pallet",
                "RESET_PARTIAL" => "Действие: RESET_PARTIAL — полный сброс mixed HU",
                _ => "Коррекция недоступна"
            };
            SourceText.Text = $"Source PRD: {preview.SourcePrdRef ?? "—"} (ID {preview.SourcePrdDocId?.ToString() ?? "—"})";
            LedgerText.Text = preview.LedgerInversion.Count == 0
                ? "Ledger-инверсия: не требуется"
                : "Ledger-инверсия: " + string.Join(
                    "; ",
                    preview.LedgerInversion.Select(line =>
                        $"item {line.ItemId}, location {line.LocationId}, {line.HuCode}: {line.SourceQty:g} → {line.CorrectionQty:g}"));
            BlockersText.Text = preview.Blockers.Count == 0
                ? string.Empty
                : string.Join(Environment.NewLine, preview.Blockers.Select(blocker => $"{blocker.Code}: {blocker.Message}"));
            ComponentsGrid.ItemsSource = preview.Components;
            await LoadHistoryAsync();
            ShowCurrentDocumentLinks();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || SynchronizeHu() || !_session.CanConfirm)
            return;

        var intent = _session.BeginConfirm(ReasonTextBox.Text);
        if (intent == null)
        {
            MessageBox.Show("Укажите причину корректировки (до 1000 символов).",
                Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true);
        try
        {
            var result = await _services.WpfProductionPalletApi.TryConfirmFillingCorrectionAsync(
                intent.RequestId, intent.HuCode, intent.Action, intent.Reason);
            _session.CompleteConfirm(result);
            if (!result.IsSuccess)
            {
                if (result.IsDefinitiveFailure)
                {
                    ClearPresentation();
                    BlockersText.Text = result.Message + "\nПолучите новый Preview.";
                }
                else
                {
                    BlockersText.Text = "Результат не подтверждён. Повторите подтверждение той же операции.";
                }

                MessageBox.Show(result.IsDefinitiveFailure
                        ? result.Message
                        : $"{result.Message}\n\nПри сетевом timeout повторите подтверждение: будет использован тот же request_id.",
                    Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ActionText.Text = "Корректировка выполнена: " + intent.HuCode;
            SourceText.Text = string.Empty;
            LedgerText.Text = string.Empty;
            BlockersText.Text = string.Empty;
            ComponentsGrid.ItemsSource = null;
            SetSuggestions(Array.Empty<string>());
            await LoadHistoryAsync();
            HistoryGrid.SelectedItem = null;
            ShowCurrentDocumentLinks();
            MessageBox.Show(
                result.Replay ? $"{result.Message}\nВозвращён сохранённый результат." : result.Message,
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void History_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _session.Pending != null)
            return;
        SynchronizeHu();
        if (_session.HuCode.Length == 0)
            return;

        SetBusy(true);
        try
        {
            await LoadHistoryAsync();
            ShowCurrentDocumentLinks();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task LoadHistoryAsync()
    {
        HistoryGrid.SelectedItem = null;
        HistoryGrid.ItemsSource = await _services.WpfProductionPalletApi.TryGetFillingCorrectionHistoryAsync(_session.HuCode);
    }

    private void NextHu_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _session.Pending != null)
            return;
        CancelSearch();
        _suppressHuInput = true;
        try
        {
            HuCombo.IsDropDownOpen = false;
            HuCombo.ItemsSource = null;
            HuCombo.SelectedIndex = -1;
            HuCombo.Text = string.Empty;
        }
        finally
        {
            _suppressHuInput = false;
        }

        _session.ChangeHu(string.Empty);
        SearchStatusText.Text = string.Empty;
        ClearPresentation();
        HuCombo.Focus();
        if (HuCombo.Template.FindName("PART_EditableTextBox", HuCombo) is WpfTextBox editor)
            editor.Focus();
    }

    private void HistoryGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is WpfHuCorrectionHistoryEntry entry)
            SetDocumentLinks(entry.SourcePrdDocId, entry.CorDocId, entry.ReplacementPrdDocId);
        else
            ShowCurrentDocumentLinks();
    }

    private void ShowCurrentDocumentLinks()
    {
        var result = _session.Result;
        SetDocumentLinks(result?.SourcePrdDocId ?? _session.Preview?.SourcePrdDocId,
            result?.CorDocId, result?.ReplacementPrdDocId);
    }

    private void SetDocumentLinks(long? source, long? cor, long? replacement)
    {
        _sourcePrdDocId = source;
        _corDocId = cor;
        _replacementPrdDocId = replacement;
        UpdateDocumentButtons();
    }

    private void UpdateDocumentButtons()
    {
        OpenSourceButton.IsEnabled = !_busy && _sourcePrdDocId.HasValue;
        OpenCorButton.IsEnabled = !_busy && _corDocId.HasValue;
        OpenReplacementButton.IsEnabled = !_busy && _replacementPrdDocId.HasValue;
    }

    private void OpenSource_Click(object sender, RoutedEventArgs e) => OpenDocument(_sourcePrdDocId);
    private void OpenCor_Click(object sender, RoutedEventArgs e) => OpenDocument(_corDocId);
    private void OpenReplacement_Click(object sender, RoutedEventArgs e) => OpenDocument(_replacementPrdDocId);

    private void OpenDocument(long? docId)
    {
        if (!_busy && docId.HasValue)
            new OperationDetailsWindow(_services, docId.Value) { Owner = this }.ShowDialog();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        if (busy)
        {
            CancelSearch();
            HuCombo.IsDropDownOpen = false;
            SearchStatusText.Text = string.Empty;
        }
        Cursor = busy ? System.Windows.Input.Cursors.Wait : null;
        UpdateControls();
    }

    private void UpdateControls()
    {
        var canChangeHu = !_busy && _session.Pending == null;
        HuCombo.IsEnabled = canChangeHu;
        PreviewButton.IsEnabled = canChangeHu;
        HistoryButton.IsEnabled = canChangeHu;
        NextHuButton.IsEnabled = canChangeHu;
        ReasonTextBox.IsEnabled = canChangeHu;
        HistoryGrid.IsEnabled = !_busy;
        CloseButton.IsEnabled = !_busy;
        ConfirmButton.IsEnabled = !_busy && _session.CanConfirm;
        UpdateDocumentButtons();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
        }
        else if (_session.Pending is { } pending)
        {
            e.Cancel = MessageBox.Show(
                $"Результат корректировки {pending.HuCode} неизвестен. При закрытии будет потерян request_id {pending.RequestId}. " +
                "Рекомендуется повторить подтверждение. Всё равно закрыть окно?",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes;
        }
        if (!e.Cancel)
            CancelSearch();
        base.OnClosing(e);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
