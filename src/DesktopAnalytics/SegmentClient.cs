using System;
using System.Diagnostics;
using Segment.Analytics;
using Segment.Concurrent;
using Segment.Serialization;

namespace DesktopAnalytics
{
	internal class SegmentClient : IClient, ICoroutineExceptionHandler
	{
		public event Action<Exception> Failed;
		private Segment.Analytics.Analytics _analytics;
		public static StatisticsMonitor StatMonitor { get; } = new StatisticsMonitor();

		/// <summary>
		/// A trait key that never reaches the server: <see cref="StripFlushMarkerPlugin"/> removes
		/// it before the identify it was attached to reaches Segment's destination plugin. Its
		/// presence just tells that plugin (and, via the thread-static flag below,
		/// <see cref="FlushAfterMarkedIdentifyPlugin"/>) that this particular identify should
		/// trigger a flush once it has actually been handed off to the destination's upload
		/// pipeline.
		/// </summary>
		internal const string FlushMarkerTraitKey = "__DesktopAnalyticsFlushAfterIdentify";

		/// <summary>
		/// Set by <see cref="StripFlushMarkerPlugin"/> and consumed by
		/// <see cref="FlushAfterMarkedIdentifyPlugin"/> moments later, on the same thread, to pass
		/// along whether the event those two plugins are currently processing (one right after the
		/// other - see the remarks on <see cref="StripFlushMarkerPlugin"/>) was a marked identify.
		/// </summary>
		[ThreadStatic] private static bool s_flushPendingOnCurrentThread;

		/// <summary>
		/// Strips <see cref="FlushMarkerTraitKey"/> from an outgoing identify's traits - so it is
		/// never sent to the server - and records whether it was present, for
		/// <see cref="FlushAfterMarkedIdentifyPlugin"/> to act on.
		/// </summary>
		/// <remarks>
		/// A thread-static flag is safe here even though the analytics dispatcher can run
		/// multiple events concurrently: for any one event, Before and After run synchronously,
		/// one right after the other, on the same dispatcher thread (see
		/// Segment.Analytics.Timeline.Process), so no other event's Before/After pair can
		/// interleave on that thread in between. This exists because
		/// Segment.Analytics.Analytics.Flush() bypasses the dispatcher queue that Identify()/
		/// Track() go through, so calling it right after Identify() otherwise usually reaches the
		/// server before the identify does. Triggering the flush from an After-stage plugin
		/// instead guarantees the identify has already reached the destination (and so is already
		/// in its upload pipeline) by the time we flush. See
		/// https://github.com/sillsdev/DesktopAnalytics.net/issues/48
		/// </remarks>
		internal class StripFlushMarkerPlugin : Plugin
		{
			public override PluginType Type => PluginType.Before;

			public override RawEvent Execute(RawEvent incomingEvent)
			{
				s_flushPendingOnCurrentThread = incomingEvent is IdentifyEvent identify &&
					identify.Traits != null && identify.Traits.Remove(FlushMarkerTraitKey);
				return incomingEvent;
			}
		}

		/// <summary>
		/// Flushes once the identify <see cref="StripFlushMarkerPlugin"/> marked has already
		/// passed through the destination stage of the same Process() call, i.e. after it has
		/// already been handed to the destination's upload pipeline.
		/// </summary>
		internal class FlushAfterMarkedIdentifyPlugin : Plugin
		{
			public override PluginType Type => PluginType.After;

			public override RawEvent Execute(RawEvent incomingEvent)
			{
				if (s_flushPendingOnCurrentThread)
				{
					s_flushPendingOnCurrentThread = false;
					Analytics.Flush();
				}
				return incomingEvent;
			}
		}

		public void Initialize(string apiSecret, string host = null, int flushAt = -1, int flushInterval = -1)
		{
			Segment.Analytics.Configuration configuration;
			if (flushAt >= 0)
			{
				if (flushInterval >= 0)
				{
					configuration = new Segment.Analytics.Configuration(apiSecret, this,
						flushAt, flushInterval, apiHost:host);
				}
				else
				{
					configuration = new Segment.Analytics.Configuration(apiSecret, this,
						flushAt, apiHost:host);
				}
			}
			else
			{
				if (flushInterval >= 0)
				{
					configuration = new Segment.Analytics.Configuration(apiSecret,
						flushInterval: flushInterval, exceptionHandler: this, apiHost:host);

				}
				else
				{
					configuration = new Segment.Analytics.Configuration(apiSecret,
						exceptionHandler: this, apiHost:host);
				}
			}

			_analytics = new Segment.Analytics.Analytics(configuration);
			_analytics.Add(StatMonitor);
			_analytics.Add(new StripFlushMarkerPlugin());
			_analytics.Add(new FlushAfterMarkedIdentifyPlugin());
		}

		public void ShutDown()
		{
			_analytics?.Flush();
		}

		public void Identify(string analyticsId, JsonObject traits, JsonObject options, bool flushImmediately = false)
		{
			// Skip the immediate flush, rather than overwrite it, on the extraordinarily
			// unlikely chance that traits already has a property under this exact key: losing
			// a caller's property silently would be worse than just not flushing right away.
			if (flushImmediately && traits != null && !traits.ContainsKey(FlushMarkerTraitKey))
				traits[FlushMarkerTraitKey] = true;
			_analytics.Identify(analyticsId, traits);
		}

		public void Track(string defaultIdForAnalytics, string eventName, JsonObject properties)
		{
			lock (StatMonitor)
				StatMonitor.Submitted++;
			_analytics.Track(eventName, properties);
		}

		public void Flush()
		{
			_analytics.Flush();
		}

		public Statistics Statistics => new Statistics(StatMonitor.Submitted,
			StatMonitor.Succeeded, StatMonitor.Failed);

		public void OnExceptionThrown(Exception e)
		{
			Debug.WriteLine($"**** Segment.IO Failed to deliver. {e.Message}");

			lock (StatMonitor)
				StatMonitor.NoteFailures();
			Failed?.Invoke(e);
		}
	}
}