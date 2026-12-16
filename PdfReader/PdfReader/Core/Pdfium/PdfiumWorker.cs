using System.Collections.Concurrent;

namespace PdfReader.Core.Pdfium;

public enum WorkPriority { High = 0, Normal = 1, Low = 2 }

/// <summary>PDFium is not thread-safe, so every native call runs on this one thread.</summary>
public static class PdfiumWorker
{
    private static readonly ConcurrentQueue<Action>[] Queues = [new(), new(), new()];
    private static readonly SemaphoreSlim Signal = new(0);

    static PdfiumWorker()
    {
        var thread = new Thread(Loop) { IsBackground = true, Name = "PDFium" };
        thread.Start();
    }

    public static Task<T> Run<T>(Func<T> func, WorkPriority priority = WorkPriority.Normal, CancellationToken token = default)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queues[(int)priority].Enqueue(() =>
        {
            if (token.IsCancellationRequested)
            {
                tcs.TrySetCanceled(token);
                return;
            }
            try { tcs.TrySetResult(func()); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { tcs.TrySetCanceled(token); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        Signal.Release();
        return tcs.Task;
    }

    public static Task Run(Action action, WorkPriority priority = WorkPriority.Normal) =>
        Run(() => { action(); return true; }, priority);

    private static void Loop()
    {
        Native.FPDF_InitLibrary();
        while (true)
        {
            Signal.Wait();
            foreach (var queue in Queues)
            {
                if (queue.TryDequeue(out var item))
                {
                    item();
                    break;
                }
            }
        }
    }
}
