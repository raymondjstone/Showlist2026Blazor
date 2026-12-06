using Hangfire;
using Hangfire.Common;
using Hangfire.States;

namespace Showlist2026.Tests.TestInfrastructure;

/// <summary>Records jobs the UI queues instead of sending them to Hangfire storage.</summary>
public sealed class FakeBackgroundJobClient : IBackgroundJobClient
{
    public List<Job> Created { get; } = new();

    public string Create(Job job, IState state)
    {
        Created.Add(job);
        return $"job-{Created.Count}";
    }

    public bool ChangeState(string jobId, IState state, string expectedState) => true;
}
