using System.Diagnostics;
using OpenTelemetry;

namespace Atoll.Api.Services.Metrics;

/// <summary>
/// Exports Blazor circuit spans under the constant name <c>Circuit</c>. The framework names each
/// circuit activity <c>Circuit &lt;id&gt;</c>, minting an unbounded operation name per connection;
/// the id already travels in the <c>aspnetcore.components.circuit.id</c> tag. The rename happens
/// in <see cref="OnEnd"/>, before the exporter reads the display name, so the stored span name and
/// the operations index stay bounded. Other Blazor spans (route, event, lifecycle) pass through.
/// </summary>
public sealed class CircuitSpanNameProcessor : BaseProcessor<Activity>
{
    private const string CircuitSourceName = "Microsoft.AspNetCore.Components.Server.Circuits";
    private const string CircuitNamePrefix = "Circuit ";

    public override void OnEnd(Activity activity)
    {
        if (string.Equals(activity.Source.Name, CircuitSourceName, StringComparison.Ordinal)
            && activity.DisplayName is { } name
            && name.StartsWith(CircuitNamePrefix, StringComparison.Ordinal))
        {
            activity.DisplayName = "Circuit";
        }
    }
}
