namespace nb.Tests;

// Tests that assert on real elapsed time: gaps between requests, how many retries fit a
// budget of seconds. They run after the parallel collections, one at a time, with nothing
// else in the process. Beside the rest of the suite on a two-core runner, an await was
// resumed through xunit's queue hundreds of milliseconds to seconds late, and that lag is
// time these tests count: CI failed three pushes running on it.
[CollectionDefinition(Name, DisableParallelization = true)]
public class WallClockCollection
{
    public const string Name = "wall clock";
}
