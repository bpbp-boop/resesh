namespace Resesh.Core.Tests;

/// <summary>
/// Serializes tests that mutate or observe process-wide state (environment variables,
/// <see cref="Resesh.Core.Ssh.SshAlgorithmPolicy.AppDefaultsSource"/>, or shared hooks).
/// </summary>
[CollectionDefinition("ProcessState", DisableParallelization = true)]
public sealed class ProcessStateCollection;
