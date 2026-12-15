using System.Windows.Controls;
using System.Windows.Threading;
using FlowStock.App;

namespace FlowStock.Server.Tests.Wpf;

public sealed class HuCorrectionSearchEditorTests
{
    [Theory]
    [InlineData(3, 0, "2368")]
    [InlineData(1, 1, "286")]
    public async Task OpeningSuggestionsPreservesTheNextEdit(int start, int length, string expected)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var window = new ProductionPalletFillingCorrectionWindow(null!) { ShowActivated = false };
                try
                {
                    window.Show();
                    var combo = (ComboBox)window.FindName("HuCombo");
                    var editor = (TextBox)combo.Template.FindName("PART_EditableTextBox", combo);
                    editor.Text = "236";
                    editor.Select(start, length);
                    window.SetSuggestions(new[] { "HU-0002368", "HU-0002369" }, openDropDown: true);
                    Assert.True(combo.IsDropDownOpen);
                    editor.SelectedText = "8";
                    Assert.Equal(expected, editor.Text);
                }
                finally
                {
                    window.Close();
                }
                finished.SetResult();
            }
            catch (Exception exception)
            {
                finished.SetException(exception);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
