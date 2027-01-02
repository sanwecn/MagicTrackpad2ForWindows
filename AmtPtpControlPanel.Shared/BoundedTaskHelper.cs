using System;
using System.Threading;
using System.Threading.Tasks;

namespace AmtPtpControlPanel.Shared
{
    internal static class BoundedTaskHelper
    {
        public static async Task AwaitBoundedAsync(Task task, CancellationToken cancellationToken)
        {
            if (task.IsCompleted)
            {
                await task.ConfigureAwait(false);
                return;
            }

            TaskCompletionSource<bool> cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelTcs.TrySetResult(true)))
            {
                Task completed = await Task.WhenAny(task, cancelTcs.Task).ConfigureAwait(false);
                if (completed == task)
                {
                    await task.ConfigureAwait(false);
                    return;
                }
            }

            ObserveFault(task);
            throw new OperationCanceledException(cancellationToken);
        }

        public static Task<T> AwaitBoundedAsync<T>(Task<T> task, CancellationToken cancellationToken)
        {
            return AwaitBoundedAsync(task, cancellationToken, NoOp<T>, false);
        }

        public static Task<T> AwaitBoundedAsync<T>(Task<T> task, CancellationToken cancellationToken, Action<T> onLateResult)
        {
            return AwaitBoundedAsync(task, cancellationToken, onLateResult, true);
        }

        private static void NoOp<T>(T value)
        {
        }

        private static async Task<T> AwaitBoundedAsync<T>(Task<T> task, CancellationToken cancellationToken, Action<T> onLateResult, bool hasCleanup)
        {
            if (task.IsCompleted)
                return await task.ConfigureAwait(false);

            TaskCompletionSource<bool> cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelTcs.TrySetResult(true)))
            {
                Task completed = await Task.WhenAny(task, cancelTcs.Task).ConfigureAwait(false);
                if (completed == task)
                    return await task.ConfigureAwait(false);
            }

            ObserveFaultAndCleanup(task, onLateResult, hasCleanup);
            throw new OperationCanceledException(cancellationToken);
        }

        private static void ObserveFault(Task task)
        {
            task.ContinueWith(
                t =>
                {
                    if (t.Exception != null)
                        GC.KeepAlive(t.Exception);
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void ObserveFaultAndCleanup<T>(Task<T> task, Action<T> onLateResult, bool hasCleanup)
        {
            task.ContinueWith(
                t =>
                {
                    if (t.IsFaulted)
                    {
                        if (t.Exception != null)
                            GC.KeepAlive(t.Exception);
                    }
                    else if (t.Status == TaskStatus.RanToCompletion && hasCleanup && onLateResult != null)
                    {
                        try
                        {
                            onLateResult(t.Result);
                        }
                        catch
                        {
                        }
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    internal static class EndpointFallbackPolicy
    {
        public static bool ShouldFallback(
            string primaryEndpoint,
            string fallbackEndpoint,
            bool success,
            DeviceIpcFailureKind failureKind,
            bool isAccessDenied,
            bool isBusy,
            bool requireMissingOpen = false,
            bool openFailed = false,
            int win32Error = 0)
        {
            if (success || string.Equals(primaryEndpoint, fallbackEndpoint, StringComparison.OrdinalIgnoreCase))
                return false;

            if (isAccessDenied || isBusy || failureKind != DeviceIpcFailureKind.Disconnected)
                return false;

            if (requireMissingOpen && !IsMissingEndpointOpen(openFailed, win32Error))
                return false;

            return true;
        }

        public static bool ShouldFallback(string primaryEndpoint, string fallbackEndpoint, UsbPipeResult primary)
        {
            return ShouldFallback(
                primaryEndpoint,
                fallbackEndpoint,
                primary.Success,
                primary.FailureKind,
                primary.IsAccessDenied,
                primary.IsBusy);
        }

        public static bool ShouldFallback(
            string primaryEndpoint,
            string fallbackEndpoint,
            IoctlResult primary,
            bool requireMissingOpen = false)
        {
            return ShouldFallback(
                primaryEndpoint,
                fallbackEndpoint,
                primary.Success,
                primary.FailureKind,
                primary.IsAccessDenied,
                primary.IsBusy,
                requireMissingOpen,
                primary.OpenFailed,
                primary.Win32Error);
        }

        public static UsbPipeResult SelectUsbFallbackResult(UsbPipeResult primary, UsbPipeResult fallback)
        {
            if (fallback.Success || fallback.TimedOut || fallback.FailureKind == DeviceIpcFailureKind.DeviceError)
                return fallback;

            return primary;
        }

        public static IoctlResult SelectBluetoothFallbackResult(
            IoctlResult primary,
            IoctlResult fallback,
            bool preservePrimaryOnFallbackOpenAccessDenied)
        {
            if (fallback.Success || fallback.IsBusy || fallback.TimedOut)
                return fallback;

            if (preservePrimaryOnFallbackOpenAccessDenied && fallback.OpenFailed && fallback.IsAccessDenied)
                return primary;

            if (IsMissingEndpointOpen(primary.OpenFailed, primary.Win32Error))
                return fallback;

            return primary;
        }

        public static bool IsMissingEndpointOpen(bool openFailed, int win32Error)
        {
            return openFailed &&
                   (win32Error == IoctlResult.ErrorFileNotFound || win32Error == IoctlResult.ErrorPathNotFound);
        }
    }
}
