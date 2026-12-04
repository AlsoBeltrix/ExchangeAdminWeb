using Microsoft.JSInterop;

namespace ExchangeAdminWeb.Services;

/// <summary>
/// Hands a file to the browser for download and writes the export's audit line when the file is sent, not after
/// the browser answers.
/// </summary>
/// <remarks>
/// <para>
/// The order is: issue the call to the browser's <c>downloadFile</c> function; once it has been issued without a
/// fault, write the caller's audit line; then wait for the browser's answer. The line therefore records that the
/// file was sent on the tab's connection. It does not record that the browser received it: a call issued while the
/// connection is down raises no fault and is simply never answered.
/// </para>
/// <para>
/// A call that completes before this method waits for it - the circuit is gone for good, or the call faulted as it
/// was made - was never sent: nothing is recorded and its exception is thrown on, as the page received it before.
/// A browser's answer always crosses the connection, so a real answer, a script error included, never arrives
/// before the wait begins.
/// </para>
/// <para>
/// After the line is written: an answer returns <c>true</c>. A script error the browser answers with is thrown on.
/// No answer - the call's time-out, or the circuit going away while it waited - returns <c>false</c> and throws
/// nothing, so the handler does not end as a cancellation and the page can say <see cref="NotConfirmed"/>.
/// </para>
/// </remarks>
public static class FileHandOver
{
    /// <summary>
    /// The browser's script function that saves a base64 payload as a file. Private, so that this method is the only
    /// way an audited export can name it.
    /// </summary>
    private const string ScriptFunction = "downloadFile";

    /// <summary>What a page shows when the file was sent and the browser did not answer.</summary>
    public const string NotConfirmed = "The file was sent to the browser, but its arrival was not confirmed.";

    /// <summary>
    /// Sends <paramref name="base64"/> as <paramref name="fileName"/>, calls <paramref name="recordSent"/> once the
    /// call is issued, and returns whether the browser answered.
    /// </summary>
    public static async Task<bool> SendAsync(IJSRuntime js, string fileName, string contentType, string base64, Action recordSent)
    {
        ArgumentNullException.ThrowIfNull(js);
        ArgumentNullException.ThrowIfNull(recordSent);

        var answer = js.InvokeVoidAsync(ScriptFunction, fileName, contentType, base64).AsTask();

        // Completed already without success: the call faulted as it was made and nothing was sent.
        if (answer.IsCompleted && !answer.IsCompletedSuccessfully)
            await answer;

        recordSent();

        try
        {
            await answer;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (JSDisconnectedException)
        {
            return false;
        }
    }
}
