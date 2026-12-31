namespace ScreenForge.Editor;

/// <summary>
/// Pano okuma işlemlerini zaman aşımı sınırlı ayrı bir STA iş parçacığında çalıştırır.
/// Gecikmeli veri (delayed rendering) üreten veya kilitli bir pano sahibi WPF arayüzünü donduramaz.
/// </summary>
internal static class SafeClipboard
{
    public static async Task<T?> RunWithTimeoutAsync<T>(
        Func<T?> action,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.TrySetResult(action());
            }
            catch
            {
                tcs.TrySetResult(default);
            }
        })
        {
            IsBackground = true,
            Name = "ScreenForge.ClipboardSta",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        try
        {
            return await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return default;
        }
        catch (OperationCanceledException)
        {
            return default;
        }
    }
}
