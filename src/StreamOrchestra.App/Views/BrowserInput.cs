namespace StreamOrchestra.App.Views;

internal static class BrowserInput
{
    // WebView2 sends accelerators to WPF before the page receives keydown.
    public const string FocusScript = """

  const isEditableTarget = () => {
    let el = document.activeElement;
    while (el?.shadowRoot?.activeElement) el = el.shadowRoot.activeElement;
    return document.designMode === 'on' || el?.isContentEditable ||
      !!el?.closest('input, textarea, select, iframe, frame, [role="textbox"]');
  };
  if (window === window.top) {
    const reportFocus = () => window.chrome?.webview?.postMessage({
      type: "editing-text", editing: !!isEditableTarget()
    });
    document.addEventListener("focusin", reportFocus, true);
    document.addEventListener("focusout", () => queueMicrotask(reportFocus), true);
    window.addEventListener("blur", reportFocus);
    window.addEventListener("focus", reportFocus);
    reportFocus();
  }

""";
}
