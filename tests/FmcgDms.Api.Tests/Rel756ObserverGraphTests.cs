using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class Rel756ObserverGraphTests
{
    [Fact]
    public void Mixed_pid_graph_is_bound_to_one_owned_database_and_foreign_events_fail_closed()
    {
        string Event(int db, int observer = 202) => $"""
            <event name="xml_deadlock_report" timestamp="2026-12-03T09:00:00Z">
              <data><value><deadlock>
                <victim-list><victimProcess id="reader"/></victim-list>
                <process-list>
                  <process id="worker" currentdb="{db}" hostpid="101" spid="52"/>
                  <process id="reader" currentdb="{db}" hostpid="{observer}" spid="58"/>
                </process-list>
                <resource-list>
                  <keylock dbid="{db}" objectname="scratch.dbo.App02EventProgress" hobtid="123">
                    <owner-list><owner id="worker" mode="X"/></owner-list>
                    <waiter-list><waiter id="reader" mode="S"/></waiter-list>
                  </keylock>
                  <keylock dbid="{db}" objectname="scratch.dbo.App02OutboxDelivery" hobtid="124">
                    <owner-list><owner id="reader" mode="S"/></owner-list>
                    <waiter-list><waiter id="worker" mode="X"/></waiter-list>
                  </keylock>
                </resource-list>
              </deadlock></value></data>
            </event>
            """;
        string Buffer(params string[] events) =>
            $"<RingBufferTarget totalEventsProcessed=\"{events.Length}\" eventCount=\"{events.Length}\" droppedCount=\"0\" truncated=\"0\">{string.Concat(events)}</RingBufferTarget>";
        var raw = Buffer(Event(6), Event(7));
        var a = Rel75DeadlockWitness.ProjectBuffer(raw, 6, [101], 0, 0, 0, 202, 7);
        var b = Rel75DeadlockWitness.ProjectBuffer(raw, 7, [101], 0, 0, 0, 202, 6);
        Assert.True(a.Complete && b.Complete);
        var graph = Assert.Single(a.Graphs);
        Assert.Equal(6, graph.DatabaseId);
        Assert.Equal(101, graph.HostPid);
        Assert.Equal(new[] { 58 }, graph.ObserverSpids);
        Assert.Equal(new[] { 58 }, graph.VictimSpids);
        Assert.True(graph.Cycle);
        Assert.Equal(2, graph.Resources.Length);
        Assert.Equal(7, Assert.Single(a.OtherOwnedDatabaseGraphs!).DatabaseId);
        Assert.Equal(6, Assert.Single(b.OtherOwnedDatabaseGraphs!).DatabaseId);
        Assert.False(Rel75DeadlockWitness.ProjectBuffer(Buffer(Event(8)), 6, [101], 0, 0, 0, 202, 7).Complete);
        Assert.False(Rel75DeadlockWitness.ProjectBuffer(Buffer(Event(6, 303)), 6, [101], 0, 0, 0, 202, 7).Complete);
        Assert.False(Rel75DeadlockWitness.ProjectBuffer(raw, 6, [101], 1, 0, 0, 202, 7).Complete);
        // Original single-host A11 projection does not accept the mixed graph.
        Assert.False(Rel75DeadlockWitness.ProjectBuffer(Buffer(Event(6)), 6, [101], 0, 0, 0).Complete);
    }
}
