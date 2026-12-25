using System.ComponentModel;
using MindAttic.Components.Electron.Host;
using MindAttic.Media.Capture.Tray;
using MindAttic.Media.Capture.UiHost.Contract;

namespace MindAttic.Media.Capture.UiHost.Methods;

/// <summary>
/// Every method of the contract (contract/capture.contract.ts, described in docs/electron/contract.md): it implements the generated
/// interface, so a method the contract gains and this lacks fails the build. One is made per call.
/// </summary>
/// <remarks>
/// Parameters come from a web page: check each before it reaches the recorder, enums included, since the wire accepts a number for
/// one. The cancellation token goes unused on purpose: a client that stops waiting must not cut off a start or an export.
/// </remarks>
internal sealed partial class CaptureMethods(CaptureHost host, IElectronHostLifetime lifetime) : ICaptureMethods, IDisposable
{
    private static readonly Done Ok = new();

    private bool _exiting;

    /// <summary>Saves any recording and stops the host, even when saving failed.</summary>
    public async Task<Done> AppExitAsync(NoParams parameters, CancellationToken cancellationToken)
    {
        _exiting = true;
        await host.ExitAsync();
        return Ok;
    }

    /// <summary>The call is over and its answer queued, so stopping the host now still sends it.</summary>
    public void Dispose()
    {
        if (_exiting) lifetime.Shutdown("exit");
    }

    /// <summary>Runs <paramref name="work"/> on the recorder's thread, its failures as the contract's errors.</summary>
    private async Task<T> Run<T>(Func<TrayController, Task<T>> work)
    {
        try
        {
            return await host.RunAsync(work);
        }
        catch (CaptureException ex)
        {
            throw Error(new CaptureFailure(CaptureKind.Recording, ex.Message, ex.Error));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            // The settings couldn't be saved, or Windows couldn't open the file or program.
            throw Refused(ex.Message);
        }
    }

    private Task<Done> Do(Action<TrayController> work) => Run(c =>
    {
        work(c);
        return Task.FromResult(Ok);
    });

    /// <summary>A capture that answers null when it worked, else why it didn't.</summary>
    private Task<Done> Try(Func<TrayController, Task<CaptureFailure?>> capture) => Run(async c =>
        await capture(c) is { } failure ? throw Error(failure) : Ok);

    private static HostMethodException Error(CaptureFailure failure) =>
        ReferenceEquals(failure, CaptureFailure.Busy)
            ? Busy(failure.Message)
            : new HostMethodException(
                failure.Error == CaptureError.TargetNotFound ? JsonRpcErrorCodes.NotFound : JsonRpcErrorCodes.Refused,
                failure.Message,
                new { captureError = failure.Error?.As<CaptureErrorName>() });

    private static HostMethodException Busy(string message) => new(JsonRpcErrorCodes.Busy, message);

    private static HostMethodException Refused(string message) => new(JsonRpcErrorCodes.Refused, message);

    private static HostMethodException NotFound(string message) => new(JsonRpcErrorCodes.NotFound, message);

    private static HostMethodException Invalid(string field, string problem) =>
        new(JsonRpcErrorCodes.InvalidParams, $"{field} {problem}.", new { fields = new[] { field } });
}
