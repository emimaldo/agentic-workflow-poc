using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using AgenticWorkflowPoC.Api.Services;

namespace AgenticWorkflowPoC.Tests.Support
{
    /// <summary>
    /// Listens to the router's spans and metrics in-process (no exporter, no OpenTelemetry SDK), plus ASP.NET Core
    /// server spans for E2E tests. Tests share one static Meter and ActivitySource, so they filter by their own
    /// tenant or session.
    /// </summary>
    public sealed class TelemetryCapture : IDisposable
    {
        private readonly ActivityListener _activities;
        private readonly MeterListener _meters;
        private readonly ConcurrentQueue<Activity> _stopped = new();
        private readonly ConcurrentQueue<Measurement> _measurements = new();

        public TelemetryCapture()
        {
            _activities = new ActivityListener
            {
                ShouldListenTo = source => source.Name is WorkflowTelemetry.SourceName or "Microsoft.AspNetCore",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => _stopped.Enqueue(activity)
            };
            ActivitySource.AddActivityListener(_activities);

            _meters = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == WorkflowTelemetry.MeterName)
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            _meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
            _meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
            _meters.Start();
        }

        public IReadOnlyList<Activity> Spans => [.. _stopped];

        public IReadOnlyList<Activity> SpansFor(string tag, string value) =>
            [.. _stopped.Where(a => Equals(a.GetTagItem(tag), value))];

        public IReadOnlyList<Measurement> Measurements(string instrument, string tenantId) =>
            [.. _measurements.Where(m => m.Instrument == instrument && Equals(m.Tag(WorkflowTelemetry.Tags.TenantId), tenantId))];

        public void Dispose()
        {
            _activities.Dispose();
            _meters.Dispose();
        }

        private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            _measurements.Enqueue(new Measurement(instrument.Name, value, tags.ToArray()));

        public sealed record Measurement(string Instrument, double Value, KeyValuePair<string, object?>[] Tags)
        {
            public object? Tag(string key) => Tags.FirstOrDefault(t => t.Key == key).Value;
        }
    }
}
