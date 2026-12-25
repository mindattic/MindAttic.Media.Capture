using MindAttic.Media.Capture.Tray;

namespace MindAttic.Media.Capture.UiHost;

/// <summary>The <c>capture.question</c> path: "Do you want to start recording?", asked while the recording already runs.</summary>
/// <param name="Id">Which question an answer is for.</param>
/// <param name="Name">The program being recorded.</param>
/// <param name="Seconds">How long it waits, from when it was asked, before the answer is Yes.</param>
/// <param name="Near">Where the program's window is.</param>
internal sealed record QuestionSlice(int Id, string Name, int Seconds, BoundsSlice Near);

/// <summary>
/// The controller's keep-recording question, held as state for the UI to show. The countdown runs here, so it ends in Yes, as the
/// tray's does, whether or not a UI is there. Used on the <see cref="CaptureThread"/>.
/// </summary>
internal sealed class KeepPrompt
{
    private TaskCompletionSource<bool>? _answer;
    private int _lastId;

    /// <summary>The open question; null with none.</summary>
    public QuestionSlice? Current { get; private set; }

    public event Action? Changed;

    /// <summary>True (keep it) on Yes, when the countdown ends, or when the recording ends first (<paramref name="ended"/>).</summary>
    public async Task<bool> AskAsync(KeepQuestion question, CancellationToken ended)
    {
        var answer = _answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = Current = new QuestionSlice(++_lastId, question.Name, question.Seconds, BoundsSlice.Of(question.Near));
        Changed?.Invoke();
        try
        {
            return await answer.Task.WaitAsync(TimeSpan.FromSeconds(question.Seconds), ended);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return true;
        }
        finally
        {
            // A new recording may have asked its own question before this one unwound.
            if (ReferenceEquals(Current, asked))
            {
                Current = null;
                Changed?.Invoke();
            }
        }
    }

    /// <summary>Answers question <paramref name="id"/>; false when it is no longer open.</summary>
    public bool Answer(int id, bool keep) => Current?.Id == id && _answer!.TrySetResult(keep);
}
