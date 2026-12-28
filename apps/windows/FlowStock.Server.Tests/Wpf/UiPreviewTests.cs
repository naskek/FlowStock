using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using FlowStock.App;

namespace FlowStock.Server.Tests.Wpf;

public sealed class UiPreviewTests
{
    [Theory]
    [InlineData("--ui-preview", true)]
    [InlineData("--ui-preview=true", false)]
    [InlineData("--dev", false)]
    [InlineData("--UI-PREVIEW", false)]
    [InlineData("", false)]
    public void Only_exact_explicit_flag_selects_preview(string argument, bool expected)
    {
        var calls = 0;
        Assert.Equal(expected, UiPreviewStartup.TryStart(new[] { argument }, _ => calls++));
        Assert.Equal(expected ? 1 : 0, calls);
    }

    [Fact]
    public async Task Order_summary_preview_uses_real_read_only_card_and_hides_for_internal()
    {
        await OnUiThread(() =>
        {
            var window = new OrderDetailsWindow(new UiPreviewContext());
            try
            {
                var group = (GroupBox)window.FindName("OrderCommercialSummaryGroup");
                var total = (TextBlock)window.FindName("OrderTotalGrossText");
                var shipped = (TextBlock)window.FindName("OrderShippedGrossText");
                var remaining = (TextBlock)window.FindName("OrderRemainingGrossText");
                var culture = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
                Assert.Equal(Visibility.Visible, group.Visibility);
                Assert.Equal(703301.94m.ToString("N2", culture) + " руб.", total.Text);
                Assert.Equal(12810m.ToString("N2", culture) + " руб.", shipped.Text);
                Assert.Equal(690491.94m.ToString("N2", culture) + " руб.", remaining.Text);
                Assert.False(((Button)window.FindName("SaveButton")).IsEnabled);
                Assert.False(((Button)window.FindName("PlanPalletsButton")).IsEnabled);
                var type = (ComboBox)window.FindName("TypeCombo");
                type.SelectedIndex = 1;
                Assert.Equal(Visibility.Collapsed, group.Visibility);
                type.SelectedIndex = 0;
                Assert.Equal(Visibility.Visible, group.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task Main_window_and_every_settings_page_are_backend_free_and_fail_closed()
    {
        await OnUiThread(() =>
        {
            var context = new UiPreviewContext();
            var main = new MainWindow(context);
            var admin = new AdminWindow(context);
            try
            {
                AssertPreviewController(main);
                AssertPreviewController(admin);
                Assert.Contains("UI Preview / DEV", main.Title);
                Assert.Equal(Visibility.Visible, ((FrameworkElement)main.FindName("UiPreviewBanner")).Visibility);
                Assert.True(((MenuItem)main.FindName("OpenSettingsMenuItem")).IsEnabled);
                Assert.True(((MenuItem)main.FindName("OpenHuRegistryMenuItem")).IsEnabled);
                main.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                typeof(MainWindow).GetMethod("OnContentRendered", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(main, new object[] { EventArgs.Empty });

                foreach (var gridName in new[]
                {
                    "WarehouseProductionStateGrid", "DocsGrid", "OrdersGrid", "StatisticsMonthlyGrid",
                    "StatisticsGroupsGrid", "ItemsGrid", "LocationsGrid", "PartnersGrid"
                })
                {
                    var grid = (DataGrid)main.FindName(gridName);
                    Assert.True(grid.Items.Count >= 12, gridName + " should have demo records");
                }
                Assert.Contains(Descendants(main).OfType<GroupBox>(),
                    group => Equals(group.Header, "Период"));
                Assert.Contains(Descendants(main).OfType<GroupBox>(),
                    group => Equals(group.Header, "Отображение и действия"));

                var tabs = (TabControl)main.FindName("MainTabs");
                for (var index = 0; index < tabs.Items.Count; index++)
                {
                    tabs.SelectedIndex = index;
                    AssertActionsDisabled(main);
                }

                var tree = (TreeView)admin.FindName("AdminNavigationTree");
                var categories = Descendants(tree).OfType<TreeViewItem>().Where(item => item.Tag is string).ToArray();
                Assert.Equal(15, categories.Length);
                Assert.DoesNotContain(categories, category => Equals(category.Tag, "update"));
                Assert.DoesNotContain(categories, category => Equals(category.Tag, "maintenance"));

                var systemPanel = (ScrollViewer)admin.FindName("SystemCategoryPanel");
                Assert.Contains(Descendants(systemPanel).OfType<GroupBox>(),
                    group => Equals(group.Header, "Обновление FlowStock"));
                Assert.Contains(Descendants(systemPanel).OfType<Button>(),
                    button => Equals(button.Content, "Проверить"));
                Assert.Contains(Descendants(systemPanel).OfType<Button>(),
                    button => Equals(button.Content, "Обновить и перезапустить"));
                foreach (var category in categories)
                {
                    category.IsSelected = true;
                    AssertActionsDisabled(admin);
                }

                var cache = (System.Collections.IDictionary)typeof(AdminWindow)
                    .GetField("_embeddedPages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(admin)!;
                Assert.Equal(12, cache.Count);
                foreach (var hosted in cache.Values)
                {
                    var controller = hosted!.GetType().GetProperty("Controller")!.GetValue(hosted)!;
                    var content = (FrameworkElement)hosted.GetType().GetProperty("Content")!.GetValue(hosted)!;
                    AssertPreviewController(controller);
                    // Exercise Loaded/re-entry and programmatic Click despite disabled actions.
                    content.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    content.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                    content.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    AssertActionsDisabled(content);
                }

                Assert.Null(typeof(MainWindow).GetField("_liveRefreshSubscription", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main));
                Assert.Null(typeof(MainWindow).GetField("_itemRequestsBadgeRefreshTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main));
                Assert.Null(typeof(MainWindow).GetField("_commercialStatisticsRefreshTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main));
                Assert.Null(typeof(AdminWindow).GetField("_updateCheckCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(admin));
            }
            finally
            {
                admin.Close();
                main.Close();
            }
        });
    }


    [Fact]
    public async Task Catalog_preview_hides_inactive_on_first_render_and_after_demo_reinitialization()
    {
        await OnUiThread(() =>
        {
            var main = new MainWindow(new UiPreviewContext());
            try
            {
                var itemsGrid = (DataGrid)main.FindName("ItemsGrid");
                var showInactive = (CheckBox)main.FindName("ShowInactiveItemsCheckBox");

                Assert.False(showInactive.IsChecked ?? false);
                // ContentRendered re-applies demo data to every grid, including
                // ItemsGrid. Previously this overwrote its initial RowFilter.
                typeof(MainWindow).GetMethod("OnContentRendered", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(main, [EventArgs.Empty]);

                Assert.Equal(16, itemsGrid.Items.Count);
                Assert.DoesNotContain(itemsGrid.Items.Cast<System.Data.DataRowView>(),
                    row => row.Row["IsActive"] is false);

                // With an unshown test window WPF IsLoaded stays false. Verify
                // the preview filtering operation directly; live event wiring
                // is exercised by the operator's exact-head visual smoke.
                var applyPreviewFilter = typeof(MainWindow).GetMethod(
                    "ApplyPreviewItemActivityFilter", BindingFlags.Instance | BindingFlags.NonPublic)!;
                showInactive.IsChecked = true;
                applyPreviewFilter.Invoke(main, null);
                Assert.Equal(24, itemsGrid.Items.Count);
                showInactive.IsChecked = false;
                applyPreviewFilter.Invoke(main, null);
                Assert.Equal(16, itemsGrid.Items.Count);

                // A subsequent preview rebuild must also respect the checkbox.
                typeof(MainWindow).GetMethod("OnContentRendered", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(main, [EventArgs.Empty]);
                Assert.Equal(16, itemsGrid.Items.Count);
            }
            finally
            {
                main.Close();
            }
        });
    }

    [Fact]
    public async Task Account_preview_shows_demo_rows_and_both_backend_free_dialogs()
    {
        await OnUiThread(() =>
        {
            var accounts = new TsdDeviceWindow(new UiPreviewContext());
            try
            {
                Assert.True(accounts.IsUiPreview);
                var grid = (DataGrid)accounts.FindName("DevicesGrid");
                Assert.Equal(6, grid.Items.Count);
                Assert.All(grid.Items.OfType<TsdDeviceInfo>(), row =>
                    Assert.StartsWith("DEMO-DEVICE-", row.DeviceId));
                Assert.False(grid.IsReadOnly);
                Assert.Null(typeof(TsdDeviceWindow)
                    .GetField("_productionServices", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(accounts));
                var account = Assert.IsType<TsdDeviceInfo>(grid.SelectedItem);
                Assert.True(((Button)accounts.FindName("CreateAccountButton")).IsEnabled);
                Assert.True(((Button)accounts.FindName("EditAccountButton")).IsEnabled);
                Assert.Null(accounts.FindName("ChangePasswordButton"));
                Assert.Null(accounts.FindName("RefreshAccountsButton"));

                foreach (var mode in new[]
                {
                    AccountDialogMode.Create, AccountDialogMode.Edit
                })
                {
                    var dialog = new TsdDeviceEditorWindow(
                        mode, mode == AccountDialogMode.Create ? null : account, null);
                    try
                    {
                        Assert.True(dialog.IsUiPreview);
                        Assert.Contains("UI Preview / DEV", dialog.Title);
                        Assert.False(((Button)dialog.FindName("SaveButton")).IsEnabled);
                        Assert.Null(dialog.PreviewSubmission);
                        Assert.Empty(((PasswordBox)dialog.FindName("NewPasswordBox")).Password);
                        Assert.Empty(((PasswordBox)dialog.FindName("ConfirmPasswordBox")).Password);
                        var profile = (StackPanel)dialog.FindName("ProfileFieldsPanel");
                        var password = (StackPanel)dialog.FindName("PasswordFieldsPanel");
                        Assert.Equal(Visibility.Visible, profile.Visibility);
                        Assert.Equal(Visibility.Visible, password.Visibility);
                        var createLogin = (StackPanel)dialog.FindName("CreateLoginPanel");
                        var editLogin = (StackPanel)dialog.FindName("EditLoginPanel");
                        var loginBox = (TextBox)dialog.FindName("LoginBox");
                        var loginDisplay = (TextBlock)dialog.FindName("LoginDisplayText");
                        Assert.Equal(mode == AccountDialogMode.Create
                            ? Visibility.Visible : Visibility.Collapsed, createLogin.Visibility);
                        Assert.Equal(mode == AccountDialogMode.Edit
                            ? Visibility.Visible : Visibility.Collapsed, editLogin.Visibility);
                        Assert.Empty(loginBox.Text);
                        Assert.Equal(mode == AccountDialogMode.Edit
                            ? account.Login : string.Empty, loginDisplay.Text);
                        Assert.Equal(FontWeights.Bold, loginDisplay.FontWeight);
                        Assert.Null(dialog.FindName("AccountNameText"));
                    }
                    finally { dialog.Close(); }
                }
            }
            finally { accounts.Close(); }
        });
    }

    [Fact]
    public async Task Account_editor_save_tracks_actual_changes_in_production_and_preview()
    {
        await OnUiThread(() =>
        {
            var account = new TsdDeviceInfo
            {
                Id = 73, DeviceId = "DEMO-DEVICE-073", Login = "operator",
                Platform = "PC", IsActive = true, AccessRole = "OPERATOR"
            };

            foreach (var preview in new[] { true, false })
            {
                var dialog = new TsdDeviceEditorWindow(
                    AccountDialogMode.Edit, account,
                    preview ? null : _ => Task.CompletedTask);
                try
                {
                    var save = (Button)dialog.FindName("SaveButton");
                    var role = (ComboBox)dialog.FindName("AccessRoleBox");
                    var platform = (ComboBox)dialog.FindName("PlatformBox");
                    var active = (CheckBox)dialog.FindName("IsActiveCheck");
                    var password = (PasswordBox)dialog.FindName("NewPasswordBox");
                    var confirmation = (PasswordBox)dialog.FindName("ConfirmPasswordBox");

                    Assert.Equal(preview, dialog.IsUiPreview);
                    Assert.False(save.IsEnabled);

                    role.SelectedIndex = 1;
                    Assert.True(save.IsEnabled);
                    role.SelectedIndex = 0;
                    Assert.False(save.IsEnabled);

                    platform.SelectedIndex = 2;
                    Assert.True(save.IsEnabled);
                    platform.SelectedIndex = 1;
                    Assert.False(save.IsEnabled);

                    active.IsChecked = false;
                    Assert.True(save.IsEnabled);
                    active.IsChecked = true;
                    Assert.False(save.IsEnabled);

                    password.Password = "demo-password";
                    Assert.True(save.IsEnabled);
                    password.Clear();
                    Assert.False(save.IsEnabled);

                    confirmation.Password = "demo-confirmation";
                    Assert.True(save.IsEnabled);
                    confirmation.Clear();
                    Assert.False(save.IsEnabled);
                }
                finally { dialog.Close(); }
            }
        });
    }

    [Fact]
    public async Task Account_preview_modal_save_closes_and_never_retains_entered_password()
    {
        await OnUiThread(() =>
        {
            var account = new TsdDeviceInfo
            {
                Id = 74, DeviceId = "DEMO-DEVICE-074", Login = "fixed_account",
                Platform = "PC", IsActive = true, AccessRole = "OPERATOR"
            };
            var dialog = new TsdDeviceEditorWindow(AccountDialogMode.Edit, account, null);
            var timeout = false;
            var watchdog = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(4)
            };
            watchdog.Tick += (_, _) =>
            {
                timeout = true;
                watchdog.Stop();
                dialog.Close();
            };
            dialog.Loaded += (_, _) =>
            {
                Dispatcher.CurrentDispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(() =>
                    {
                        var save = (Button)dialog.FindName("SaveButton");
                        Assert.False(save.IsEnabled);
                        ((ComboBox)dialog.FindName("AccessRoleBox")).SelectedIndex = 1;
                        ((PasswordBox)dialog.FindName("NewPasswordBox")).Password = "do-not-retain";
                        ((PasswordBox)dialog.FindName("ConfirmPasswordBox")).Password = "do-not-retain";
                        Assert.True(save.IsEnabled);
                        save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    }));
            };
            try
            {
                watchdog.Start();
                Assert.True(dialog.ShowDialog());
                Assert.False(timeout);
                Assert.True(dialog.IsUiPreview);
                var saved = Assert.IsType<AccountEditSubmission>(dialog.PreviewSubmission);
                Assert.Equal(account.Login, saved.Login);
                Assert.Equal("ADMIN", saved.AccessRole);
                Assert.Null(saved.Password);
                Assert.Equal("OPERATOR", account.AccessRole);
            }
            finally
            {
                watchdog.Stop();
                if (dialog.IsVisible) dialog.Close();
            }
        });
    }

    [Fact]
    public async Task Account_preview_inline_edits_change_only_synthetic_rows()
    {
        await OnUiThread(() =>
        {
            var accounts = new TsdDeviceWindow(new UiPreviewContext());
            try
            {
                var grid = (DataGrid)accounts.FindName("DevicesGrid");
                Assert.False(grid.IsReadOnly);
                Assert.True(((DataGridTextColumn)grid.Columns[0]).IsReadOnly);
                Assert.True(((DataGridTextColumn)grid.Columns[4]).IsReadOnly);
                Assert.Equal("ID аккаунта", grid.Columns[4].Header);
                Assert.IsType<DataGridTemplateColumn>(grid.Columns[1]);
                Assert.IsType<DataGridTemplateColumn>(grid.Columns[2]);
                Assert.IsType<DataGridTemplateColumn>(grid.Columns[3]);

                var original = Assert.IsType<TsdDeviceInfo>(grid.Items[0]);
                var reverted = 0;
                var inline = typeof(TsdDeviceWindow)
                    .GetMethod("SaveInlineAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var task = (Task)inline.Invoke(accounts,
                [
                    original, "BOTH", false, "ADMIN", new Action(() => reverted++)
                ])!;
                Assert.True(task.IsCompletedSuccessfully);
                var updated = Assert.IsType<TsdDeviceInfo>(grid.Items[0]);
                Assert.Equal(original.Id, updated.Id);
                Assert.Equal(original.Login, updated.Login);
                Assert.Equal("BOTH", updated.Platform);
                Assert.False(updated.IsActive);
                Assert.Equal("ADMIN", updated.AccessRole);
                Assert.Equal(0, reverted);
            }
            finally { accounts.Close(); }
        });
    }

    [Fact]
    public async Task Account_edit_dialog_preserves_original_login_and_can_submit_password()
    {
        await OnUiThread(() =>
        {
            var account = new TsdDeviceInfo
            {
                Id = 42,
                DeviceId = "DEMO-DEVICE-042",
                Login = "fixed_login",
                Platform = "PC",
                IsActive = true,
                AccessRole = "OPERATOR"
            };
            AccountEditSubmission? received = null;
            var dialog = new TsdDeviceEditorWindow(
                AccountDialogMode.Edit, account, request =>
                {
                    received = request;
                    return Task.CompletedTask;
                });
            var watchdog = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(4)
            };
            var timedOut = false;
            watchdog.Tick += (_, _) =>
            {
                timedOut = true;
                watchdog.Stop();
                dialog.Close();
            };
            dialog.Loaded += (_, _) =>
            {
                Dispatcher.CurrentDispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(() =>
                    {
                        var login = (TextBox)dialog.FindName("LoginBox");
                        Assert.Equal(Visibility.Collapsed,
                            ((StackPanel)dialog.FindName("CreateLoginPanel")).Visibility);
                        Assert.Equal("fixed_login",
                            ((TextBlock)dialog.FindName("LoginDisplayText")).Text);
                        // Hidden create-only input cannot rename the existing account.
                        login.Text = "tampered_login";
                        ((PasswordBox)dialog.FindName("NewPasswordBox")).Password = "new-password";
                        ((PasswordBox)dialog.FindName("ConfirmPasswordBox")).Password = "new-password";
                        ((Button)dialog.FindName("SaveButton")).RaiseEvent(
                            new RoutedEventArgs(ButtonBase.ClickEvent));
                    }));
            };
            try
            {
                watchdog.Start();
                Assert.True(dialog.ShowDialog());
                Assert.False(timedOut);
                var submission = Assert.IsType<AccountEditSubmission>(received);
                Assert.Equal("fixed_login", submission.Login);
                Assert.Equal("new-password", submission.Password);
                Assert.Equal("PC", submission.Platform);
                Assert.True(submission.IsActive);
            }
            finally
            {
                watchdog.Stop();
                if (dialog.IsVisible) dialog.Close();
            }
        });
    }

    [Fact]
    public async Task Account_modal_validation_does_not_submit_incomplete_credentials()
    {
        await OnUiThread(() =>
        {
            var calls = 0;
            var dialog = new TsdDeviceEditorWindow(
                AccountDialogMode.Create, null,
                _ => { calls++; return Task.CompletedTask; });
            try
            {
                ((TextBox)dialog.FindName("LoginBox")).Text = "test_login";
                var save = (Button)dialog.FindName("SaveButton");
                save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(0, calls);
                Assert.Equal(Visibility.Visible,
                    ((TextBlock)dialog.FindName("ErrorText")).Visibility);

                ((PasswordBox)dialog.FindName("NewPasswordBox")).Password = "test-secret";
                ((PasswordBox)dialog.FindName("ConfirmPasswordBox")).Password = "other-secret";
                save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(0, calls);
                Assert.Equal(Visibility.Visible,
                    ((TextBlock)dialog.FindName("ErrorText")).Visibility);
            }
            finally { dialog.Close(); }
        });
    }

    [Fact]
    public async Task Account_modal_closes_after_successful_save_instead_of_cancelling_its_own_close()
    {
        await OnUiThread(() =>
        {
            var submissions = 0;
            var timedOut = false;
            var dialog = new TsdDeviceEditorWindow(
                AccountDialogMode.Create, null, request =>
                {
                    Assert.Equal("new_operator", request.Login);
                    Assert.Equal("test-secret", request.Password);
                    submissions++;
                    return Task.CompletedTask;
                });
            var watchdog = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(4)
            };
            watchdog.Tick += (_, _) =>
            {
                timedOut = true;
                watchdog.Stop();
                dialog.Close();
            };
            dialog.Loaded += (_, _) =>
            {
                Dispatcher.CurrentDispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(() =>
                    {
                        ((TextBox)dialog.FindName("LoginBox")).Text = "new_operator";
                        ((PasswordBox)dialog.FindName("NewPasswordBox")).Password = "test-secret";
                        ((PasswordBox)dialog.FindName("ConfirmPasswordBox")).Password = "test-secret";
                        ((Button)dialog.FindName("SaveButton")).RaiseEvent(
                            new RoutedEventArgs(ButtonBase.ClickEvent));
                    }));
            };
            try
            {
                watchdog.Start();
                var result = dialog.ShowDialog();
                Assert.False(timedOut, "Successful save must close the modal without waiting for a watchdog.");
                Assert.True(result);
                Assert.Equal(1, submissions);
            }
            finally
            {
                watchdog.Stop();
                if (dialog.IsVisible) dialog.Close();
            }
        });
    }

    [Fact]
    public async Task Hu_registry_preview_is_populated_and_safe_without_services()
    {
        await OnUiThread(() =>
        {
            var hu = new HuRegistryWindow(new UiPreviewContext());
            try
            {
                Assert.True(hu.IsUiPreview);
                var registry = (DataGrid)hu.FindName("RegistryGrid");
                var composition = (DataGrid)hu.FindName("CompositionGrid");
                var state = (ComboBox)hu.FindName("StateFilter");
                Assert.Equal(24, registry.Items.Count);
                registry.SelectedIndex = 0;
                Assert.NotEmpty(composition.Items);
                state.SelectedIndex = 2; // ACTIVE
                Assert.Equal(6, registry.Items.Count);
                Assert.All(Descendants(hu).OfType<Button>(), button =>
                {
                    if (button.Content as string != "Закрыть")
                        Assert.False(button.IsEnabled);
                });
                Assert.Null(typeof(HuRegistryWindow)
                    .GetField("_liveRefreshSubscription", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(hu));
            }
            finally { hu.Close(); }
        });
    }

    [Fact]
    public async Task Price_list_catalog_button_remains_enabled_after_repeated_preview_preparation_and_tab_render()
    {
        await OnUiThread(() =>
        {
            var main = new MainWindow(new UiPreviewContext());
            try
            {
                var button = (Button)main.FindName("CatalogPriceListsButton");
                Assert.True(button.IsEnabled);
                UiPreviewContext.Prepare(main);
                UiPreviewContext.Prepare(main);
                Assert.Equal(1, main.Title.Split("[UI Preview / DEV]").Length - 1);
                Assert.True(button.IsEnabled);
                Assert.Contains("Демо-прайс-листы", button.ToolTip?.ToString());

                // Show the real WPF window, as the regression was only visible
                // after Catalog became the selected tab in an actual devui run.
                main.Show();
                var tabs = (TabControl)main.FindName("MainTabs");
                var catalog = tabs.Items.Cast<TabItem>().Single(t => Equals(t.Header, "Каталог"));
                tabs.SelectedItem = catalog;
                main.UpdateLayout();
                // No Dispatcher.Run in the test STA thread, so Loaded need not
                // fire automatically; exercise the real Loaded route directly.
                button.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, button));
                Assert.True(button.IsEnabled);
                Assert.True(button.IsHitTestVisible);
                Assert.Contains("Демо-прайс-листы", button.ToolTip?.ToString());

                // Other mutating Catalog actions remain disabled.
                Assert.False(((Button)main.FindName("ItemEditButton")).IsEnabled);
            }
            finally
            {
                main.Close();
            }
        });
    }

    [Fact]
    public async Task Price_list_ui_preview_uses_only_demo_data_and_can_switch_modes_without_backend()
    {
        await OnUiThread(() =>
        {
            var main = new MainWindow(new UiPreviewContext());
            var window = new CommercialPriceListWindow(new UiPreviewContext());
            try
            {
                Assert.True(main.IsUiPreview);
                Assert.True(((Button)main.FindName("CatalogPriceListsButton")).IsEnabled);
                Assert.True(window.IsUiPreview);
                Assert.Null(typeof(CommercialPriceListWindow)
                    .GetField("_productionServices", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(window));
                Assert.Contains("UI Preview / DEV", window.Title);
                var grid = (DataGrid)window.FindName("ReportGrid");
                Assert.NotEmpty(grid.Items);
                Assert.True(grid.IsReadOnly);
                Assert.True(((Button)window.FindName("RefreshButton")).IsEnabled);
                Assert.False(((Button)window.FindName("ExportExcelButton")).IsEnabled);
                Assert.False(((Button)window.FindName("ExportPdfButton")).IsEnabled);
                Assert.All(grid.Items.OfType<WpfCommercialPriceListRow>(), row =>
                    Assert.True(row.ItemId is >= 11 and <= 16));

                var product = CommercialPriceListWindow.BuildPreviewReport(
                    new WpfCommercialPriceListQuery("item", null, 11, null, null, null, null,
                        true, false, false));
                Assert.Equal(3, product.TotalCount); // base + 2 active explicit prices
                Assert.Equal(2, product.Items.Count(row => row.RowKind == "PARTNER"));
                Assert.Contains(product.Items, row => row.PartnerPriceGross == 0m
                    && row.EffectivePriceGross == 0m);

                var partner = CommercialPriceListWindow.BuildPreviewReport(
                    new WpfCommercialPriceListQuery("partner", 103, null, null, null, null, null,
                        true, true, false));
                Assert.Contains(partner.Items, row => row.PartnerPriceIsActive == false
                    && row.PriceSource == "ITEM_DEFAULT");
                Assert.DoesNotContain(partner.Items, row => row.PartnerId != 103);
            }
            finally
            {
                window.Close();
                main.Close();
            }
        });
    }

    [Fact]
    public async Task Event_journal_preview_uses_real_layout_filters_and_safe_read_only_details()
    {
        await OnUiThread(() =>
        {
            var window = new IncomingRequestsWindow(new UiPreviewContext());
            try
            {
                var grid = (DataGrid)window.FindName("NotificationsGrid");
                Assert.Equal(5, grid.Items.Count);
                Assert.All(grid.Items.Cast<BusinessNotificationRow>(), row => Assert.DoesNotContain("CUSTOMER_ORDER_", row.Summary));
                grid.SelectedIndex = 1;
                Assert.Contains("частично отгружен", ((BusinessNotificationRow)grid.SelectedItem).Summary);
                Assert.Contains("осталось 1200", ((BusinessNotificationRow)grid.SelectedItem).Details);
                foreach (var name in new[] { "MarkNotificationReadButton", "MarkAllNotificationsReadButton", "OpenNotificationOrderButton", "OpenNotificationDocButton" })
                    Assert.False(((Button)window.FindName(name)).IsEnabled);
                var root = (FrameworkElement)window.Content;
                root.Measure(new Size(1320, 690)); root.Arrange(new Rect(0, 0, 1320, 690)); root.UpdateLayout();
                Assert.True(grid.ActualWidth > 500);
                Assert.True(grid.Columns[1].ActualWidth >= 400);
                Assert.True(grid.Columns[1].ActualWidth > grid.ActualWidth - 200);
                var exportPath = Environment.GetEnvironmentVariable("FLOWSTOCK_EVENT_JOURNAL_PREVIEW_PNG");
                if (!string.IsNullOrWhiteSpace(exportPath))
                {
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1320, 690, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    var background = new System.Windows.Media.DrawingVisual();
                    using (var drawing = background.RenderOpen()) drawing.DrawRectangle(System.Windows.Media.Brushes.White, null, new Rect(0, 0, 1320, 690));
                    bitmap.Render(background);
                    bitmap.Render(root);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var output = System.IO.File.Create(exportPath);
                    encoder.Save(output);
                }
                ((TextBox)window.FindName("NotificationSearchBox")).Text = "SO-2026-044";
                Descendants(window).OfType<Button>().Single(button => Equals(button.Content, "Найти")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Single(grid.Items.Cast<BusinessNotificationRow>());
                Assert.Contains("полностью отгружен", ((BusinessNotificationRow)grid.Items[0]).Summary);
            }
            finally { window.Close(); }
        });
    }

    private static void AssertPreviewController(object controller)
    {
        Assert.True((bool)controller.GetType().GetProperty("IsUiPreview")!.GetValue(controller)!);
        Assert.Null(controller.GetType().GetField("_productionServices", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(controller));
        var error = Assert.Throws<TargetInvocationException>(() => controller.GetType()
            .GetProperty("_services", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(controller));
        Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Equal(UiPreviewContext.OperationUnavailable, error.InnerException!.Message);
    }

    private static void AssertActionsDisabled(DependencyObject root)
    {
        foreach (var element in Descendants(root))
        {
            if (element is Button button && button.Content as string != "Закрыть")
            {
                // Account preview buttons open presentation-only dialogs. They
                // deliberately cannot persist data; don't invoke a modal from
                // this generic event-probing loop.
                if (button.Name is "CreateAccountButton" or "EditAccountButton" or "CatalogPriceListsButton" or "ItemRequestsButton")
                {
                    // These only navigate to local, non-persisting demo dialogs.
                    // Their enabled state depends on the currently selected row.
                    continue;
                }
                Assert.False(button.IsEnabled);
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.False(button.IsEnabled);
            }
            if (element is DataGrid grid)
            {
                // Only synthetic accounts allow inline changes in memory.
                Assert.Equal(grid.Name == "DevicesGrid" ? false : true, grid.IsReadOnly);
                Assert.NotEmpty(grid.Items);
            }
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        foreach (var element in Descendants(child)) yield return element;
    }

    private static async Task OnUiThread(Action action)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                action();
                result.SetResult();
            }
            catch (Exception exception) { result.SetException(exception); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try { await result.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { Assert.True(thread.Join(TimeSpan.FromSeconds(10))); }
    }
}
