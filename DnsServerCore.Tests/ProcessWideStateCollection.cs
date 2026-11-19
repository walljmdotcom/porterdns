using Xunit;

namespace DnsServerCore.Tests;

/// <summary>
/// For tests that change process-wide statics, such as the outbound source addresses and excluded UDP ports
/// that loading dns.config sets. xUnit runs this collection alone, after the parallel ones, so no other
/// test sees the changed values.
/// </summary>
[CollectionDefinition(nameof(ProcessWideStateCollection), DisableParallelization = true)]
public sealed class ProcessWideStateCollection;
