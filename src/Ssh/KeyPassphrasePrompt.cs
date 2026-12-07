using Renci.SshNet;
using TermThing.Diagnostics;
using TermThing.Sessions;

namespace TermThing.Ssh;

/// <summary>
/// Prompts for an encrypted private key's passphrase and checks it against the key
/// before handing it back, so a mistyped passphrase is never cached as the session's
/// transient secret. (It used to be: the failure then surfaced later as a key-load
/// error rather than an auth error, nothing cleared it, and every relaunch reused it
/// until the app was restarted.)
/// </summary>
internal static class KeyPassphrasePrompt
{
    /// <summary>
    /// Returns a passphrase that decrypts <paramref name="keyFilePath"/>, re-prompting
    /// after each wrong one, or <c>null</c> if the user cancels.
    /// </summary>
    public static async Task<string?> PromptUntilValidAsync(
        ISessionPromptHost promptHost, string keyFilePath, string? hostname)
    {
        while (true)
        {
            var passphrase = await promptHost.PromptForPassphraseAsync(keyFilePath, hostname);
            if (passphrase is null) return null;

            string? error = null;
            try
            {
                await Task.Run(() => { using var _ = new PrivateKeyFile(keyFilePath, passphrase); });
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            if (error is null) return passphrase;

            Log.Warn("ssh", $"Passphrase for {keyFilePath} rejected: {error}");
            await promptHost.ShowErrorAsync("Wrong passphrase",
                $"The passphrase did not unlock the key:\n{keyFilePath}\n\n{error}");
        }
    }
}
