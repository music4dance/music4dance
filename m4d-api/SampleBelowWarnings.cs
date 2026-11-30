using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.ApplicationInsights.WindowsServer.TelemetryChannel;

namespace m4dApi;

/// <summary>
/// Adaptive sampling for everything except warnings, errors and exceptions, which always go
/// through. The limit warnings (<c>passed its soft daily limit</c>, <c>reached its daily cap</c>)
/// are logged once per episode and drive alerts, so losing one loses the alert; under load the
/// SDK's default sampling would drop most of them. Program.cs turns the default off and adds this.
/// </summary>
public class SampleBelowWarnings : ITelemetryProcessor
{
    // The SDK's own default
    public const double MaxItemsPerSecond = 5;

    private readonly ITelemetryProcessor _next;
    private readonly AdaptiveSamplingTelemetryProcessor _sampler;

    public SampleBelowWarnings(ITelemetryProcessor next)
    {
        _next = next;
        _sampler = new AdaptiveSamplingTelemetryProcessor(next) { MaxTelemetryItemsPerSecond = MaxItemsPerSecond };
    }

    public static bool AlwaysKeep(ITelemetry item) => item switch
    {
        TraceTelemetry trace => trace.SeverityLevel >= SeverityLevel.Warning,
        ExceptionTelemetry => true,
        _ => false,
    };

    public void Process(ITelemetry item)
    {
        if (AlwaysKeep(item))
        {
            _next.Process(item);
        }
        else
        {
            _sampler.Process(item);
        }
    }
}
