using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Folio.MediaWorker;

/// <summary>
/// Entry point for the isolated media decoding worker hosting <see cref="NamedPipeWorkerServer"/>.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (!TryParsePipeId(args, out string? pipeId))
        {
            Console.Error.WriteLine("Folio.MediaWorker: missing or invalid --pipe-id argument.");
            return 1;
        }

        _ = TryParseOptionalArg(args, "--broker-pipe", out string? brokerPipeName);
        bool allowPathFallback = !HasFlag(args, "--disable-path-fallback");

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        Console.CancelKeyPress += cancelHandler;
        await using var brokerClient = new NamedPipeHandleBrokerClient(brokerPipeName);
        try
        {
            LowIntegrityGuard.Apply();

            var generator = new ThumbnailGenerator(brokerClient, logger: null, allowPathFallback: allowPathFallback);
            var tensorExtractor = new TensorExtractor(brokerClient, logger: null, allowPathFallback: allowPathFallback);
            var server = new NamedPipeWorkerServer(
                pipeId!,
                generator,
                logger: null,
                exitAfterClientDisconnect: true,
                tensorExtractor: tensorExtractor);

            await server.RunAsync(cts.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return 0;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"Folio.MediaWorker pipe error: {ex.GetType().Name}");
            return 2;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    internal static bool TryParsePipeId(string[] args, out string? pipeId) =>
        TryParseOptionalArg(args, "--pipe-id", out pipeId);

    internal static bool HasFlag(string[] args, string flagName)
    {
        foreach (string arg in args)
        {
            if (string.Equals(arg, flagName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryParseOptionalArg(string[] args, string flagName, out string? value)
    {
        value = null;

        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flagName, StringComparison.Ordinal))
            {
                string candidate = args[i + 1].Trim();
                if (IsValidPipeToken(candidate))
                {
                    value = candidate;
                    return true;
                }

                return false;
            }
        }

        return false;
    }

    private static bool IsValidPipeToken(string candidate)
    {
        if (string.IsNullOrEmpty(candidate) || candidate.Length > 64)
        {
            return false;
        }

        foreach (char ch in candidate)
        {
            if (!char.IsLetterOrDigit(ch) && ch is not ('_' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}
