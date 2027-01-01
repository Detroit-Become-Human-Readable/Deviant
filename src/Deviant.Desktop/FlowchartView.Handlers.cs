using System.Windows;
using System.Windows.Automation;
using Deviant.Browser;
using Deviant.Formats.Narrative;

namespace Deviant.Desktop;

public partial class FlowchartView
{
    private FlowchartHandlerInspection? handlers;
    private CancellationTokenSource? handlerRequest;
    private sealed record HandlerRow(FlowchartHandler Method)
    {
        public string Title => Method.Name;
        public string Summary => $"Registered method · instruction {Method.Assignment.Pc}";
        public string AccessibleName => $"{Title}. {Summary}";
        public override string ToString() => AccessibleName;
    }

    private void CancelHandlerRequest()
    {
        var pending = handlerRequest;
        handlerRequest = null;
        pending?.Cancel();
    }

    private void RetireHandlers()
    {
        CancelHandlerRequest();
        handlers?.Dispose();
        handlers = null;
        HandlerOptions.Visibility = Visibility.Collapsed;
        HandlerStatus.Text = "";
    }

    private void FilterHandlers()
    {
        CancelHandlerRequest();
        HandlerOptions.Visibility = Visibility.Visible;
        EvidenceExplanation.Text = "Only direct, guarded calls are checked. Other code can still trigger a method.";
        EvidenceSearchLabel.Content = "_Find registered method";
        AutomationProperties.SetName(EvidenceSearch, "Find registered method");
        AutomationProperties.SetName(EvidenceList, "Registered chart methods");
        var term = EvidenceSearch.Text.Trim();
        HandlerRow[] rows;
        try
        {
            rows = handlers?.Template.Methods.Where(m => m.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.Name, StringComparer.Ordinal).Select(m => new HandlerRow(m)).ToArray() ?? [];
        }
        catch (Exception) { EvidenceNotice("Handler evidence expired. Reopen the chart."); return; }
        EvidenceCount.Text = handlers == null ? "" : $"{rows.Length} matching methods";
        EvidenceList.ItemsSource = rows;
        EvidenceList.SelectedIndex = rows.Length == 0 ? -1 : 0;
        ShowHandler();
    }

    private void ShowHandler(string? notice = null)
    {
        var row = EvidenceList.SelectedItem as HandlerRow;
        FlowchartTemplate? template;
        FlowchartHandlerReport? report;
        try { template = handlers?.Template; report = handlers?.Report; }
        catch (Exception) { EvidenceNotice("Handler evidence expired. Reopen the chart."); return; }
        if (row?.Method != report?.Selected) report = null;
        HandlerAction.Text = handlerRequest != null ? "Cancel lookup" : handlers == null ? "Load registered methods" :
            report?.More == true ? "Continue caller search" : "Check selected callers";
        AutomationProperties.SetName(CheckHandler, HandlerAction.Text);
        CheckHandler.IsEnabled = handlerRequest != null || handlers == null || row != null && sceneHints > 0 &&
            (report == null || report.More);
        HandlerStatus.Text = notice ?? (handlerRequest != null ? "Checking scripts…" :
            template == null ? "Load methods from the chart update script." :
            report == null ? $"{sceneHints} candidate groups · callers unchecked" :
            $"{report.Groups}/{sceneHints} groups · {report.Bundles}/{report.Candidates} bundles · {report.Scripts} scripts" +
            $" · {report.BundleBytes / 1048576d:0.##} MiB" +
            (report.Issues > 0 ? $" · {report.Issues} analysis warnings" : "") +
            (report.More ? " · more available" : report.Limited ? " · search limited" : " · selected scope only"));
        if (row == null || template == null) { ClearEvidenceDetails(); return; }
        EvidenceSelection.Visibility = Visibility.Visible;
        EvidenceSelection.ScrollToTop();
        EvidenceSourceSection.Header = "Registration and call sites";
        EvidenceDetails.Text = report == null ? "Registered in the chart update script." :
            report.References.Count == 0 ? "No verified caller in the scripts checked." :
            $"{report.References.Count} guarded calls · " + string.Join(", ", report.References
                .Select(r => r.Update.SourceLabel ?? $"Bundle {r.Source.Chunk.Ordinal}").Distinct().Take(6));
        var method = row.Method;
        EvidenceSources.Text = $"Update object {template.Owner.ObjectId:X16} (local)\nTemplate {template.Id:D}\n" +
            $"Bundle {template.Registration.Prototype.Ordinal} · {template.Registration.Prototype.MemberPath} · instruction {template.Registration.Pc}\n" +
            $"Method assigned at byte {method.Assignment.Extent.Offset} · {method.Closure.MemberPath}" +
            (report == null ? "" : $"\n{report.Analyzed} scripts contained the literal name. " +
                "Indirect calls and unsupported code may be missing.") +
            string.Concat((report?.References ?? []).Select(r =>
                $"\n\n{r.Update.SourceLabel ?? "Scene script"} · group {r.Declaration.Group.Ordinal} · object {r.Declaration.Owner.ObjectId:X16}\n" +
                $"Update reference at byte {r.Update.ObjectId.Offset} · script key {r.Key:X16}\n" +
                $"Bundle {r.Source.Chunk.Ordinal} · {r.Call.Invoke.Prototype.MemberPath}\n" +
                $"Activation site {r.Call.Activate.Pc} · instance lookup {r.Call.Lookup.Pc} · test {r.Call.Test.Pc} true\n" +
                $"Call {r.Call.Invoke.Pc} · byte {r.Call.Invoke.Extent.Offset}"));
    }

    private async void CheckHandlerClicked(object sender, RoutedEventArgs args)
    {
        if (handlerRequest != null) { CancelHandlerRequest(); ShowHandler("Lookup cancelled."); return; }
        if (disposed || EvidenceFilter.SelectedItem != HandlerFilter || EvidencePanel.Visibility != Visibility.Visible ||
            snapshot is not {} source || localizationBudget is not {} budget ||
            evidenceResult?.Evidence is not {} existing || !CheckEvidenceSource()) return;
        var selected = (EvidenceList.SelectedItem as HandlerRow)?.Method;
        var previous = handlers;
        using var request = new CancellationTokenSource();
        handlerRequest = request;
        ShowHandler();
        FlowchartHandlerInspection? pending = null;
        string? notice = null;
        try
        {
            if (previous == null)
                pending = await FlowchartHandlerInspection.OpenAsync(source, existing, budget, request.Token);
            else if (selected != null)
                pending = await previous.FindAsync(source, selected, budget,
                    previous.Report is { More: true } last && last.Selected == selected, request.Token);
            if (pending == null || handlerRequest != request || request.IsCancellationRequested || disposed ||
                !ReferenceEquals(snapshot, source) || evidenceResult?.Evidence != existing) return;
            _ = pending.Template;
            handlers = pending;
            pending = null;
            previous?.Dispose();
        }
        catch (OperationCanceledException) { notice = "Lookup cancelled."; }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Handler lookup unavailable: " + error.Message);
            notice = "Could not verify the selected scripts.";
        }
        finally
        {
            pending?.Dispose();
            if (handlerRequest == request)
            {
                handlerRequest = null;
                if (CheckEvidenceSource())
                {
                    if (previous == null && handlers != null) FilterHandlers();
                    else ShowHandler(notice);
                }
            }
        }
    }
}
