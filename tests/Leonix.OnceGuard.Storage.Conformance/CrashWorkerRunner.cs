using System.Diagnostics;
using System.Text;

namespace Leonix.OnceGuard.Storage.Conformance;

/// <summary>
/// Runs the crash worker child process (test T15): it claims a key, writes a business row, announces READY and then waits
/// until this runner kills it. The parent then checks that nothing was left behind.
/// </summary>
public static class CrashWorkerRunner
{
    public static async Task RunAndKillAsync(
        string provider,
        string connectionString,
        string schema,
        IdempotencyKey key,
        CancellationToken cancellationToken = default)
    {
        var workerAssembly = FindWorkerAssembly();
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(workerAssembly);
        startInfo.ArgumentList.Add(provider);
        startInfo.ArgumentList.Add(connectionString);
        startInfo.ArgumentList.Add(schema);
        startInfo.ArgumentList.Add(key.Scope);
        startInfo.ArgumentList.Add(key.Value);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the crash worker process.");

        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var output = new StringBuilder();

        var readyTask = WaitForLineAsync(process.StandardOutput, "READY", output, cancellationToken);
        var exitedTask = process.WaitForExitAsync(cancellationToken);
        var first = await Task.WhenAny(readyTask, exitedTask).WaitAsync(cancellationToken).ConfigureAwait(false);

        var ready = first == readyTask && await readyTask.ConfigureAwait(false);
        if (!ready)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            var error = await errorTask.ConfigureAwait(false);
            throw new InvalidOperationException(
                $"The crash worker did not reach READY. Exit code: {(process.HasExited ? process.ExitCode : -1)}. " +
                $"Output: {output} Error: {error}");
        }

        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> WaitForLineAsync(
        StreamReader reader,
        string marker,
        StringBuilder output,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                return false;
            }

            output.AppendLine(line);
            if (string.Equals(line, marker, StringComparison.Ordinal))
            {
                return true;
            }
        }
    }

    private static string FindWorkerAssembly()
    {
        var baseDirectory = new DirectoryInfo(AppContext.BaseDirectory);
        DirectoryInfo? child = null;
        var current = baseDirectory;
        while (current is not null && !string.Equals(current.Name, "bin", StringComparison.OrdinalIgnoreCase))
        {
            child = current;
            current = current.Parent;
        }

        if (current is null || child is null || current.Parent?.Parent is null)
        {
            throw new InvalidOperationException($"Could not locate the tests directory from '{AppContext.BaseDirectory}'.");
        }

        // <tests>/<project>/bin/<configuration>/<framework>: the tests directory is two levels above "bin".
        var testsRoot = current.Parent.Parent;
        var configuration = child.Name;
        var targetFramework = baseDirectory.Name;
        var worker = Path.Combine(
            testsRoot.FullName,
            "Leonix.OnceGuard.CrashWorker",
            "bin",
            configuration,
            targetFramework,
            "Leonix.OnceGuard.CrashWorker.dll");

        if (!File.Exists(worker))
        {
            throw new FileNotFoundException("The crash worker assembly was not found. Build the solution first.", worker);
        }

        return worker;
    }
}
