using ArchLens.Model;

namespace ArchLens.Tests;

public sealed class RuntimeDiagnosticsTests
{
    [Fact]
    public void Report_InvokesSubscribersWithEventPayload()
    {
        RuntimeDiagnosticEvent? received = null;
        var failure = new InvalidOperationException("boom");
        Action<RuntimeDiagnosticEvent> handler = e => received = e;
        ArchLensDiagnostics.DiagnosticReported += handler;
        try
        {
            ArchLensDiagnostics.Report("test", "diagnostic message", failure);
        }
        finally
        {
            ArchLensDiagnostics.DiagnosticReported -= handler;
        }

        var payload = Assert.IsType<RuntimeDiagnosticEvent>(received);
        Assert.Equal("test", payload.Category);
        Assert.Equal("diagnostic message", payload.Message);
        Assert.Same(failure, payload.Exception);
    }

    [Fact]
    public void Report_HandlesThrowingSubscriberSafely()
    {
        var invoked = false;
        Action<RuntimeDiagnosticEvent> handler = _ =>
        {
            invoked = true;
            throw new InvalidOperationException("subscriber failure");
        };
        ArchLensDiagnostics.DiagnosticReported += handler;
        try
        {
            ArchLensDiagnostics.Report("test", "throwing subscriber", new InvalidOperationException("inner"));
        }
        finally
        {
            ArchLensDiagnostics.DiagnosticReported -= handler;
        }

        Assert.True(invoked);
    }

    [Fact]
    public void Report_IsNoOpWhenUnsubscribed()
    {
        ArchLensDiagnostics.Report("test", "no subscribers", new InvalidOperationException("ignored"));
    }
}
