using BenchmarkDotNet.Running;
using Leonix.OnceGuard.Benchmarks;

// BenchmarkDotNet micro-benchmarks (B1, B2, B5), or a throughput harness (B3, B4, B6):
//   dotnet run -c Release --project benchmarks/Leonix.OnceGuard.Benchmarks -- --filter '*'
//   dotnet run -c Release --project benchmarks/Leonix.OnceGuard.Benchmarks -- --throughput b3 distinct 60
// Connection strings come from ONCEGUARD_BENCH_POSTGRES and ONCEGUARD_BENCH_SQLSERVER.
if (args.Length > 0 && args[0] == "--throughput")
{
    return await ThroughputHarness.RunAsync(args[1..]);
}

BenchmarkSwitcher.FromAssembly(typeof(ClaimBenchmarks).Assembly).Run(args);
return 0;
