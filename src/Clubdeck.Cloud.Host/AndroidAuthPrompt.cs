using System.Text;

namespace Clubdeck.Cloud.Host;

/// <summary>
/// Reads short-lived secrets (password, SMS code) either from a non-echoing terminal prompt or
/// from stdin when input is redirected / a *-stdin flag is used. Nothing is ever echoed or logged.
/// Command-line arguments are intentionally not supported for secrets.
/// </summary>
internal static class AndroidAuthPrompt
{
    public static string? ReadSecret(string prompt, bool forceStdin)
    {
        if (forceStdin || Console.IsInputRedirected)
            return Console.In.ReadLine();

        Console.Error.Write(prompt);
        var buffer = new StringBuilder();
        try
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (buffer.Length > 0) buffer.Length--;
                    continue;
                }
                if (key.KeyChar != '\0')
                    buffer.Append(key.KeyChar);
            }
        }
        finally
        {
            Console.Error.WriteLine();
        }
        return buffer.ToString();
    }
}
