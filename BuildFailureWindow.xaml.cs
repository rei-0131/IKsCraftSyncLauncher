using System.Windows;
using IKsCraftSyncLauncher.Services;

namespace IKsCraftSyncLauncher;

public partial class BuildFailureWindow : Window
{
    readonly BuildDiagnostics report;

    internal BuildFailureWindow(BuildDiagnostics report)
    {
        InitializeComponent();
        this.report = report;
        Details.Text = report.Report;
    }

    internal static bool Copy(string text)
    {
        try { System.Windows.Clipboard.SetText(text); return true; }
        catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }

    void CopyAll_Click(object sender, RoutedEventArgs e) => CopyText(report.Report);
    void CopyLog_Click(object sender, RoutedEventArgs e) => CopyText(report.Log);
    void CopyText(string text)
    {
        if (Copy(text)) Feedback.Text = "コピーしました";
        else
        {
            Details.Focus();
            Details.Select(Details.Text.Length - text.Length,text.Length);
            Feedback.Text = "Ctrl+C でコピーしてください";
        }
    }
}
