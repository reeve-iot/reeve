namespace Reeve.Mobile.Controls;

public sealed class ClaimingWebView : WebView
{
    public Func<bool>? ClaimWhile { get; set; }
}
