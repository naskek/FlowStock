namespace FlowStock.App;

/// <summary>Локальное состояние одной операции; ссылки истории не управляют подтверждением.</summary>
internal sealed class HuCorrectionSession
{
    internal string HuCode { get; private set; } = string.Empty;
    internal WpfHuCorrectionPreviewResult? Preview { get; private set; }
    internal WpfHuCorrectionConfirmResult? Result { get; private set; }
    internal HuCorrectionIntent? Pending { get; private set; }

    internal bool CanConfirm => Pending != null ||
        (Result == null && Preview?.CanConfirm == true && !string.IsNullOrWhiteSpace(Preview.Action));

    internal bool ChangeHu(string? text)
    {
        var hu = NormalizeHu(text);
        if (hu == HuCode || Pending != null)
            return false;

        HuCode = hu;
        ClearPreview();
        return true;
    }

    internal void ClearPreview()
    {
        if (Pending != null)
            return;
        Preview = null;
        Result = null;
    }

    internal bool AcceptPreview(string requestedHu, WpfHuCorrectionPreviewResult preview)
    {
        if (Pending != null || HuCode != NormalizeHu(requestedHu))
            return false;

        ClearPreview();
        if (!preview.IsSuccess || HuCode.Length == 0 || HuCode != NormalizeHu(preview.HuCode))
            return false;

        Preview = preview;
        return true;
    }

    internal HuCorrectionIntent? BeginConfirm(string? reason)
    {
        if (Pending != null)
            return Pending;

        var normalizedReason = (reason ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (!CanConfirm || normalizedReason.Length == 0 || normalizedReason.Length > 1000)
            return null;

        Pending = new HuCorrectionIntent(Guid.NewGuid(), HuCode, Preview!.Action!, normalizedReason);
        return Pending;
    }

    internal void CompleteConfirm(WpfHuCorrectionConfirmResult result)
    {
        if (Pending == null)
            return;
        if (!result.IsSuccess && !result.IsDefinitiveFailure)
            return; // Неизвестный outcome: сохранить весь payload, а не только UUID.

        Pending = null;
        Preview = null;
        Result = result.IsSuccess ? result : null;
    }

    internal static string NormalizeHu(string? text) => (text ?? string.Empty).Trim().ToUpperInvariant();
}

internal sealed record HuCorrectionIntent(Guid RequestId, string HuCode, string Action, string Reason);
