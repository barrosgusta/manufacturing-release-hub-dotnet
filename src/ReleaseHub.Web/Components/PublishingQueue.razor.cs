using System.Data.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;
using ReleaseHub.Web.Security;

namespace ReleaseHub.Web.Components;

public partial class PublishingQueue
{
    [CascadingParameter] private Task<AuthenticationState> Session { get; set; } = default!;
    [Parameter] public string? Filter { get; set; }
    [Parameter] public string? Page { get; set; }
    [PersistentState] public OperationsSnapshot? Snapshot { get; set; }

    private readonly CancellationTokenSource stopping = new();
    private Task? poll;
    private bool Busy { get; set; }
    private string? Error { get; set; }
    private string? Notice { get; set; }
    private ReleaseActor? Operator { get; set; }
    private OperationRow? Selected { get; set; }
    private ElementReference reasonField;
    private bool focusReason;
    private string Reason { get; set; } = "";

    protected override async Task OnInitializedAsync()
    {
        Operator = await GetOperatorAsync();
        if (Snapshot is null)
            await RefreshAsync();
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender && Snapshot is not null)
            poll = PollAsync(stopping.Token);
    }

    private async Task<ReleaseActor?> GetOperatorAsync()
    {
        var user = (await Session).User;
        return (await Authorization.AuthorizeAsync(user, ReleaseAccess.Recover)).Succeeded
            ? ReleaseAccess.Actor(user, ReleaseAccess.Recover) : null;
    }

    private async Task RefreshAsync()
    {
        if (Busy || Selected is not null)
            return;
        Busy = true;
        try
        {
            if (!(await Authorization.AuthorizeAsync((await Session).User, ReleaseAccess.Read)).Succeeded)
            {
                Snapshot = null;
                Error = "Sign in again to view operations.";
                return;
            }
            var page = Page is null ? 1 : int.TryParse(Page, out var number) ? number : 0;
            Snapshot = await Operations.ReadAsync(Filter, page, stopping.Token);
            Error = null;
        }
        catch (ReleaseRuleException error) { Error = error.Message; }
        catch (DbException error)
        {
            Logger.LogWarning(error, "Could not refresh the publishing queue.");
            Error = "Refresh failed. The displayed counts may be out of date.";
        }
        finally { Busy = false; }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await InvokeAsync(async () =>
                {
                    if (Busy || Selected is not null)
                        return;
                    await RefreshAsync();
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (focusReason && Selected is not null)
        {
            focusReason = false;
            try { await reasonField.FocusAsync(); }
            catch (JSDisconnectedException) { }
        }
    }

    private void Begin(OperationRow row)
    {
        Selected = row;
        focusReason = true;
        Reason = "";
        Notice = null;
    }

    private void Cancel()
    {
        Selected = null;
        Reason = "";
    }

    private async Task SubmitAsync()
    {
        if (Busy || Selected is not { } row)
            return;
        Busy = true;
        try
        {
            Operator = await GetOperatorAsync();
            if (Operator is null)
            {
                Cancel();
                Error = "An operator role is required to request recovery.";
                return;
            }
            var request = new RecoveryRequest(row.AvailableAction, row.RecoveryVersion, Reason);
            var result = await Operations.RequestAsync(row.ReleaseId, request, Operator, stopping.Token);
            Notice = result == RecoveryResult.Queued
                ? $"{ActionLabel(row)} requested for {row.AssemblyId} · {row.Revision}. Follow progress in the audit trail."
                : "The job changed. No action was queued. Review its current status.";
            Cancel();
        }
        catch (ReleaseRuleException error) { Error = error.Message; }
        catch (Exception error) when (error is DbException or Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            Logger.LogWarning(error, "Could not confirm recovery for release {ReleaseId}.", row.ReleaseId);
            Cancel();
            Notice = "The request could not be confirmed. Check the audit trail before trying again.";
        }
        finally { Busy = false; }
        await RefreshAsync();
    }

    private static (string Key, string Label, string Icon, int Count)[] Metrics(OperationsSnapshot data) =>
    [
        ("reconciliation", "Unconfirmed", "alert", data.Reconciliation),
        ("failed", "Failed", "failed", data.Failed),
        ("active", "In progress", "clock", data.Active),
        ("published", "Published", "check-circle", data.Published)
    ];

    private string PageUrl(int page) => $"/operations?filter={Snapshot!.Filter}&page={page}";

    private static string QueueHeading(string filter) => filter switch
    {
        "reconciliation" => "Unconfirmed receipts",
        "failed" => "Failed deliveries",
        "active" => "In progress",
        "published" => "Published releases",
        _ => "Needs attention"
    };

    private static string ActionLabel(OperationRow row) =>
        row.AvailableAction == RecoveryRequest.CheckReceipt ? "Check receipt" : "Retry delivery";

    private static string NextStep(OperationRow row) => row.Status switch
    {
        "Published" => $"ERP version {row.ErpVersion}",
        "Publishing" => "The worker is awaiting an ERP response.",
        "Pending" => $"Queued for {row.NextActionAt:dd MMM HH:mm:ss} UTC",
        "NeedsReconciliation" when row.AvailableAction is null => "Receipt check queued or in progress.",
        "NeedsReconciliation" => $"Next automatic check at {row.NextActionAt:dd MMM HH:mm:ss} UTC",
        "Failed" when row.NextActionAt is null => "Review the error and import a fresh revision for approval.",
        "Failed" when row.AvailableAction is null => $"Retry available at {row.NextActionAt:dd MMM HH:mm:ss} UTC",
        _ => "The ERP rejected the delivery before committing it. One retry is available."
    };

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        if (poll is not null) await poll;
        stopping.Dispose();
    }
}
