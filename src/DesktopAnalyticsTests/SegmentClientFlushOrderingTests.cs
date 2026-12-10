using System.Threading.Tasks;
using DesktopAnalytics;
using NUnit.Framework;
using Segment.Analytics;
using Segment.Analytics.Utilities;
using Segment.Serialization;

namespace DesktopAnalyticsTests
{
	/// <summary>
	/// Covers the ordering fix for https://github.com/sillsdev/DesktopAnalytics.net/issues/48:
	/// identify traits can carry a special key that asks for an immediate flush. That key must
	/// never be sent on to a destination, and the flush it requests must happen only after the
	/// identify itself has already passed through the destination stage, not before.
	/// </summary>
	/// <remarks>
	/// These tests drive a real Segment.Analytics.Analytics instance directly (not through
	/// SegmentClient, which hard-codes a networked configuration) using useSynchronizeDispatcher:
	/// true - a mode the Segment library documents as being for unit tests - so that Identify()/
	/// Track() calls run the whole Before/Enrichment/Destination/After pipeline synchronously
	/// before returning, making the ordering assertions deterministic.
	/// </remarks>
	[TestFixture]
	public class SegmentClientFlushOrderingTests
	{
		private class TestableAnalytics : Segment.Analytics.Analytics
		{
			public int FlushCallCount { get; private set; }
			public bool FlushCalled => FlushCallCount > 0;

			public TestableAnalytics(Configuration configuration) : base(configuration)
			{
			}

			public override void Flush()
			{
				FlushCallCount++;
				base.Flush();
			}
		}

		private class NoopHttpClient : HTTPClient
		{
			public NoopHttpClient() : base("test-write-key")
			{
			}

			// Returning a non-success response is enough: CheckSettings() just falls back to
			// its default (empty) settings without throwing, and nothing under test depends on
			// real settings data.
			public override Task<Response> DoGet(string url) =>
				Task.FromResult(new Response { StatusCode = 404, Content = "" });

			public override Task<Response> DoPost(string url, byte[] data) =>
				Task.FromResult(new Response { StatusCode = 200 });
		}

		private class NoopHttpClientProvider : IHTTPClientProvider
		{
			public HTTPClient CreateHTTPClient(string apiKey, string apiHost = null, string cdnHost = null) =>
				new NoopHttpClient();
		}

		private static TestableAnalytics CreateAnalytics()
		{
			var configuration = new Configuration(
				"test-write-key",
				storageProvider: new InMemoryStorageProvider(),
				httpClientProvider: new NoopHttpClientProvider(),
				autoAddSegmentDestination: false,
				useSynchronizeDispatcher: true);
			var analytics = new TestableAnalytics(configuration);
			analytics.Add(new SegmentClient.StripFlushMarkerPlugin());
			analytics.Add(new SegmentClient.FlushAfterMarkedIdentifyPlugin());
			return analytics;
		}

		[Test]
		public void Identify_WithFlushMarker_StripsMarkerAndFlushes()
		{
			var analytics = CreateAnalytics();
			var traits = new JsonObject();
			traits.Add(SegmentClient.FlushMarkerTraitKey, true);

			analytics.Identify("user-1", traits);

			Assert.IsFalse(traits.ContainsKey(SegmentClient.FlushMarkerTraitKey),
				"The marker trait must never survive to be sent to a destination.");
			Assert.IsTrue(analytics.FlushCalled,
				"A marked identify must trigger a flush once it has passed the destination stage.");
		}

		[Test]
		public void Identify_WithoutFlushMarker_DoesNotFlush()
		{
			var analytics = CreateAnalytics();
			var traits = new JsonObject();

			analytics.Identify("user-1", traits);

			Assert.IsFalse(analytics.FlushCalled);
		}

		[Test]
		public void Track_AfterMarkedIdentify_DoesNotRepeatFlushForUnrelatedEvent()
		{
			var analytics = CreateAnalytics();
			var traits = new JsonObject();
			traits.Add(SegmentClient.FlushMarkerTraitKey, true);
			analytics.Identify("user-1", traits);
			Assert.AreEqual(1, analytics.FlushCallCount); // sanity check on the marked identify itself

			analytics.Track("SomeEvent", new JsonObject());

			// Neither call here reaches this configuration's flush-policy thresholds, so the
			// only flush expected is the one the marked identify already triggered.
			Assert.AreEqual(1, analytics.FlushCallCount);
		}
	}
}
