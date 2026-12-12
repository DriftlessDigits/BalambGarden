using Xunit;

// Engine tests share static display state (WindowFormat.TwelveHourClock), so xUnit runs
// the suite in series by design rather than racing across test classes.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
