# SPDX-License-Identifier: GPL-3.0-only

# Run with pwsh -STA. Exercises the viewport in memory; no project build or mailbox required.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework
$references = (Get-ChildItem "$PSHOME\ref\*.dll").FullName + @(
    [Windows.Threading.Dispatcher].Assembly.Location
    [Windows.FrameworkElement].Assembly.Location
    [Windows.Media.Visual].Assembly.Location
)
$source = @'
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
'@
$source += "`n" + (Get-Content -Raw (Join-Path $PSScriptRoot 'VirtualMessageList.cs')) + "`n"
$source += @'
public static class ViewportProbe
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 250 && !done(); i++) await Task.Delay(10);
        Check(done(), "Timed out waiting for viewport.");
    }

    static async Task Exercise()
    {
        int calls = 0, errors = 0;
        var picker = new ListBox { IsSynchronizedWithCurrentItem = false };
        var blocked = new TaskCompletionSource<IReadOnlyDictionary<int,object>>();
        CancellationToken last = default;
        using var list = new VirtualMessageList(Dispatcher.CurrentDispatcher, int.MaxValue,
            (start, length, stop) => {
                last = stop;
                Check(length <= 128, "Unbounded range.");
                if (++calls == 1 || calls == 4) return blocked.Task;
                var result = new Dictionary<int,object>();
                for (int i = start; i < start + length; i++)
                    if (i != 501) result.Add(i, new object());
                return Task.FromResult<IReadOnlyDictionary<int,object>>(result);
            }, _ => errors++, () => picker.SelectedIndex);
        picker.ItemsSource = list;
        list.SetViewport(0, 20);
        await Until(() => calls == 1);
        list.SetViewport(32000, 20);
        list.SetViewport(500, 20);
        Check(last.IsCancellationRequested, "Superseded load not cancelled.");
        blocked.SetResult(new Dictionary<int,object> { [0] = new object() });
        await Until(() => list[500] is not VirtualMessageList.Placeholder);
        Check(calls == 2 && list[0] is VirtualMessageList.Placeholder &&
            list[501] is VirtualMessageList.Placeholder, "Stale, sparse or duplicate result.");
        picker.SelectedIndex = 500;
        object selected = picker.SelectedItem;
        list.SetViewport(int.MaxValue - 1, 20);
        await Until(() => list[int.MaxValue - 1] is not VirtualMessageList.Placeholder);
        Check(ReferenceEquals(picker.SelectedItem, selected) && ReferenceEquals(list[500], selected)
            && list[502] is VirtualMessageList.Placeholder, "Selection or eviction failed.");
        blocked = new();
        list.SetViewport(100, 20);
        await Until(() => calls == 4);
        picker.ItemsSource = null;
        list.Dispose();
        Check(last.IsCancellationRequested, "Discarded source not cancelled.");
        blocked.SetException(new Exception("stale failure"));
        await Task.Delay(75);
        Check(errors == 0, "Reported an obsolete error.");
    }

    public static void Run()
    {
        var frame = new DispatcherFrame();
        Exception? error = null;
        Dispatcher.CurrentDispatcher.InvokeAsync(new Action(async () => {
            try { await Exercise(); }
            catch (Exception ex) { error = ex; }
            finally { frame.Continue = false; }
        }));
        Dispatcher.PushFrame(frame);
        if (error != null) throw error;
    }
}
'@
Add-Type -TypeDefinition $source -ReferencedAssemblies $references
[DoodleMail.Desktop.ViewportProbe]::Run()
'Virtual message viewport checks passed.'
