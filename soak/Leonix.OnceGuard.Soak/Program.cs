using Leonix.OnceGuard.Soak;

// Soak harness for test T17: DbRelay delivers an outbox message and the consumer uses OnceGuard in its own transaction.
// The consumer process is killed at random between the commit and the acknowledgement, so DbRelay redelivers messages.
// Invariant: every message appears in the sink exactly once.
//   run <postgres|sqlserver> <count> <chaos-seconds>   produce, chaos, drain, verify
//   produce <postgres|sqlserver> <count>
//   consume <postgres|sqlserver> <seconds>
//   verify <postgres|sqlserver> <expected-count>
// Connection strings: ONCEGUARD_SOAK_POSTGRES / ONCEGUARD_SOAK_SQLSERVER. Schema: ONCEGUARD_SOAK_SCHEMA (default onceguard_soak).
return await SoakRunner.RunAsync(args);
