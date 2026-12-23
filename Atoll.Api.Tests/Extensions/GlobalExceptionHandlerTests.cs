using Atoll.Api.Services.Packages;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Atoll.Api.Tests.Extensions;

public class GlobalExceptionHandlerTests
{
    [Test]
    public async Task TryHandleAsync_PackageConflict_MapsTo409AndLogsAtDebug()
    {
        var logger = new CapturingLogger();
        var handler = new GlobalExceptionHandler(logger, new StubProblemDetailsService());
        var context = new DefaultHttpContext();

        var handled = await handler.TryHandleAsync(
            context,
            new PackageConflictException("shelly"),
            CancellationToken.None);

        await Assert.That(handled).IsTrue();
        await Assert.That(context.Response.StatusCode).IsEqualTo(StatusCodes.Status409Conflict);

        var entry = await Assert.That(logger.Entries).HasSingleItem();
        using (Assert.Multiple())
        {
            await Assert.That(entry.Level).IsEqualTo(LogLevel.Debug);
            await Assert.That(entry.Exception).IsNull();
            await Assert.That(entry.Message).Contains("shelly");
        }
    }

    [Test]
    public async Task TryHandleAsync_UnexpectedException_MapsTo500AndLogsAtError()
    {
        var logger = new CapturingLogger();
        var handler = new GlobalExceptionHandler(logger, new StubProblemDetailsService());
        var context = new DefaultHttpContext();

        var boom = new InvalidOperationException("boom");
        var handled = await handler.TryHandleAsync(context, boom, CancellationToken.None);

        await Assert.That(handled).IsTrue();
        await Assert.That(context.Response.StatusCode).IsEqualTo(StatusCodes.Status500InternalServerError);

        var entry = await Assert.That(logger.Entries).HasSingleItem();
        using (Assert.Multiple())
        {
            await Assert.That(entry.Level).IsEqualTo(LogLevel.Error);
            await Assert.That(entry.Exception).IsSameReferenceAs(boom);
        }
    }

    private sealed class CapturingLogger : ILogger<GlobalExceptionHandler>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add(new LogEntry(logLevel, exception, formatter(state, exception)));
    }

    private sealed record LogEntry(LogLevel Level, Exception? Exception, string Message);

    private sealed class StubProblemDetailsService : IProblemDetailsService
    {
        public ValueTask WriteAsync(ProblemDetailsContext context) => ValueTask.CompletedTask;

        public ValueTask<bool> TryWriteAsync(ProblemDetailsContext context) => ValueTask.FromResult(true);
    }
}
