using OmniBridge.App.Dialogs;
using OmniBridge.Core.Models;

namespace OmniBridge.App;

/// <summary>
/// Shows the local approval dialogs on the UI thread. Requests can arrive from the relay
/// network thread or from a task worker thread; the dialog is always created on the UI thread.
/// If the request is cancelled (claim expired, task cancelled) the dialog closes and the
/// awaiting operation receives an OperationCanceledException.
/// </summary>
internal sealed class WinFormsInteraction : IUserInteraction
{
    private readonly MainForm _host;

    public WinFormsInteraction(MainForm host)
    {
        _host = host;
    }

    public Task<ApprovalOutcome> RequestTaskApprovalAsync(TaskApprovalRequest request, CancellationToken ct)
    {
        return ShowModal(
            () => new ApprovalDialog(request),
            form => form is ApprovalDialog d ? d.Outcome : ApprovalOutcome.Rejected,
            form => { if (form is ApprovalDialog d) d.CancelledBySystem = true; },
            ct);
    }

    public Task<bool> RequestPairingApprovalAsync(PairingRequestInfo request, CancellationToken ct)
    {
        return ShowModal(
            () => new PairingApprovalDialog(request),
            form => form is PairingApprovalDialog d && d.Approved,
            form => { if (form is PairingApprovalDialog d) d.CancelledBySystem = true; },
            ct);
    }

    private Task<T> ShowModal<T>(Func<Form> create, Func<Form, T> readResult, Action<Form> markCancelled, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (ct.IsCancellationRequested)
        {
            tcs.SetCanceled(ct);
            return tcs.Task;
        }

        void Open()
        {
            if (tcs.Task.IsCompleted) return;
            Form? dialog = null;
            try
            {
                _host.RestoreForPrompt();
                dialog = create();
                var local = dialog;
                using var registration = ct.Register(() =>
                {
                    try
                    {
                        markCancelled(local);
                        if (!local.IsDisposed)
                        {
                            local.BeginInvoke(new Action(() =>
                            {
                                if (!local.IsDisposed) local.Close();
                            }));
                        }
                    }
                    catch
                    {
                        // dialog already closed or handle gone
                    }
                });
                if (_host.Visible && _host.WindowState != FormWindowState.Minimized) local.ShowDialog(_host);
                else local.ShowDialog();
                var cancelledBySystem = local is ApprovalDialog ad ? ad.CancelledBySystem
                    : local is PairingApprovalDialog pd && pd.CancelledBySystem;
                if (cancelledBySystem || ct.IsCancellationRequested) tcs.TrySetCanceled(ct);
                else tcs.TrySetResult(readResult(local));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                try { dialog?.Dispose(); } catch { /* ignore */ }
            }
        }

        try
        {
            if (_host.IsDisposed || !_host.IsHandleCreated)
            {
                tcs.SetCanceled(ct);
                return tcs.Task;
            }
            _host.BeginInvoke(new Action(Open));
        }
        catch
        {
            tcs.TrySetCanceled(ct);
        }
        return tcs.Task;
    }
}
