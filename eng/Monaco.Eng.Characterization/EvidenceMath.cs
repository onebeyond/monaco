using System.Globalization;
using System.Text.Json.Nodes;

namespace Monaco.Eng.Characterization;

sealed class RequestComputation
{
	public int DispatchOrdinal;
	public int CycleOrdinal;
	public string RequestIdentitySha256 = "";
	public int HttpStatusCode;
	public bool Success;
	public long ElapsedMicroseconds;
}

sealed class MessageComputation
{
	public int MessageOrdinal;
	public int PublisherIndex;
	public string PayloadIdentitySha256 = "";
	public long CompletionOffsetMicroseconds;
	public bool Acknowledged;
}

sealed class ArmComputation
{
	public bool Enabled;
	public long DurationMicroseconds;
	public long CpuStart;
	public long CpuEnd;
	public long AllocatedStart;
	public long AllocatedEnd;
	public long[] Rss = [];
	public RequestComputation[] Requests = [];
	public MessageComputation[] Messages = [];
	public bool Present = true;
	public bool Broken;
	public bool ZeroDenominator;
	public int Successful;
	public int Failed;
	public double Primary = double.NaN;
	public long HostCpu;
	public long HostAllocated;
	public double SteadyRss = double.NaN;
	public double CpuPerWork = double.NaN;
	public double AllocPerWork = double.NaN;
}

sealed class PairComputation
{
	public int Index;
	public bool Present;
	public bool OrderValid;
	public bool Complete;
	public string Order = "";
	public ArmComputation First = new();
	public ArmComputation Second = new();
	public ArmComputation? Disabled;
	public ArmComputation? Enabled;
	public double PrimaryDelta = double.NaN;
	public double CpuDelta = double.NaN;
	public double AllocationDelta = double.NaN;
	public double RssDelta = double.NaN;
	public double RssBytes = double.NaN;
	public bool ZeroDenominator;
}

sealed class OutageComputation
{
	public bool Present;
	public bool Complete;
	public long[] Healthy = [];
	public long[] Outage = [];
	public double[] Rolling = [];
	public double HealthyMedian;
	public double MaximumAdditional;
	public bool AdditionalExceeded;
	public double PlateauSlope;
	public bool PlateauExceeded;
	public double Minute2;
	public double Minute3;
	public double MinuteIncrease;
	public bool MinuteExceeded;
	public bool ZeroDenominator;
	public OutageDraft Source = OutageDraft.Flat();
}

static class EvidenceMath
{
	public static ArmComputation FromDraft(ArmDraft draft, bool worker)
	{
		var arm = new ArmComputation
		{
			Enabled = draft.Enabled,
			DurationMicroseconds = draft.DurationMicroseconds,
			CpuStart = 0,
			CpuEnd = draft.CpuMicroseconds,
			AllocatedStart = 0,
			AllocatedEnd = draft.AllocatedBytes,
			Rss = draft.RssSamples ?? Filled(draft.RssValue, 120)
		};
		if (draft.MissingMeasurement)
		{
			arm.Broken = true;
			return arm;
		}

		if (worker)
			arm.Messages = draft.Messages is null ? SyntheticMessages(draft) : FromMessages(draft.Messages);
		else
			arm.Requests = draft.Requests is null ? SyntheticRequests(draft) : FromRequests(draft.Requests);

		Derive(arm, worker);
		return arm;
	}

	public static void Derive(ArmComputation arm, bool worker)
	{
		if (arm.DurationMicroseconds <= 0 || arm.CpuEnd < arm.CpuStart || arm.AllocatedEnd < arm.AllocatedStart || arm.Rss.Length != 120)
			arm.Broken = true;

		if (arm.Rss.Any(sample => sample < 0))
			arm.Broken = true;

		if (worker)
			DeriveMessages(arm);
		else
			DeriveRequests(arm);

		if (arm.Broken)
			return;

		arm.HostCpu = arm.CpuEnd - arm.CpuStart;
		arm.HostAllocated = arm.AllocatedEnd - arm.AllocatedStart;
		arm.SteadyRss = Median(arm.Rss.Skip(60).ToArray());
		if (arm.Successful >= 1)
		{
			arm.CpuPerWork = (double)arm.HostCpu / arm.Successful;
			arm.AllocPerWork = (double)arm.HostAllocated / arm.Successful;
		}
		else
		{
			arm.ZeroDenominator = true;
			arm.Broken = true;
		}

		if (worker)
		{
			if (arm.DurationMicroseconds == 0)
				arm.ZeroDenominator = true;
			else if (arm.Successful >= 1)
				arm.Primary = arm.Successful / (arm.DurationMicroseconds / 1_000_000d);
		}
	}

	public static PairComputation Pair(PairDraft? draft, int index, bool worker)
	{
		var pair = new PairComputation { Index = index, Present = draft is not null };
		if (draft is null)
		{
			pair.OrderValid = false;
			return pair;
		}

		pair.First = FromDraft(draft.First, worker);
		pair.Second = FromDraft(draft.Second, worker);
		var enabledFirst = index % 2 == 0;
		pair.Order = enabledFirst ? "enabled_then_disabled" : "disabled_then_enabled";
		pair.OrderValid = enabledFirst
			? pair.First.Enabled && !pair.Second.Enabled
			: !pair.First.Enabled && pair.Second.Enabled;
		pair.Disabled = pair.First.Enabled ? pair.Second : pair.First;
		pair.Enabled = pair.First.Enabled ? pair.First : pair.Second;
		if (pair.Disabled.Enabled || !pair.Enabled.Enabled || ReferenceEquals(pair.Disabled, pair.Enabled))
			pair.OrderValid = false;

		if (!pair.OrderValid || pair.First.Broken || pair.Second.Broken || pair.First.ZeroDenominator || pair.Second.ZeroDenominator)
		{
			pair.ZeroDenominator = pair.First.ZeroDenominator || pair.Second.ZeroDenominator;
			return pair;
		}

		ApplyDeltas(pair, worker);
		return pair;
	}

	public static void ApplyDeltas(PairComputation pair, bool worker)
	{
		if (pair.Disabled is null || pair.Enabled is null)
			return;

		if (pair.Disabled.Primary == 0 || pair.Disabled.CpuPerWork == 0 || pair.Disabled.AllocPerWork == 0 || pair.Disabled.SteadyRss == 0)
		{
			pair.ZeroDenominator = true;
			return;
		}

		pair.PrimaryDelta = worker
			? (pair.Disabled.Primary - pair.Enabled.Primary) / pair.Disabled.Primary * 100d
			: (pair.Enabled.Primary - pair.Disabled.Primary) / pair.Disabled.Primary * 100d;
		pair.CpuDelta = (pair.Enabled.CpuPerWork - pair.Disabled.CpuPerWork) / pair.Disabled.CpuPerWork * 100d;
		pair.AllocationDelta = (pair.Enabled.AllocPerWork - pair.Disabled.AllocPerWork) / pair.Disabled.AllocPerWork * 100d;
		pair.RssDelta = (pair.Enabled.SteadyRss - pair.Disabled.SteadyRss) / pair.Disabled.SteadyRss * 100d;
		pair.RssBytes = pair.Enabled.SteadyRss - pair.Disabled.SteadyRss;
		pair.Complete = IsFinite(pair.PrimaryDelta) && IsFinite(pair.CpuDelta) && IsFinite(pair.AllocationDelta) && IsFinite(pair.RssDelta) && IsFinite(pair.RssBytes);
		if (!pair.Complete)
			pair.ZeroDenominator = true;
	}

	public static OutageComputation Outage(OutageDraft? draft)
	{
		var result = new OutageComputation { Present = draft is not null, Source = draft ?? OutageDraft.Flat() };
		if (draft is null || draft.Incomplete || draft.Recovery is null || draft.FirstFresh is null)
			return result;

		result.Healthy = draft.HealthyRss ?? Filled(1_000_000, 60);
		result.Outage = draft.OutageRss ?? Filled(1_000_000, 180);
		if (result.Healthy.Length != 60 || result.Outage.Length != 180)
			return result;

		if (result.Healthy.Any(sample => sample < 0) || result.Outage.Any(sample => sample < 0))
			return result;

		if (draft.BusinessSuccessfulWorkCount < 1 || draft.BusinessFailedBecauseOfTelemetryCount < 0 || draft.ExporterFailureOrDropDiagnosticCount < 0 || draft.RuntimeHostRestartCount < 0)
			return result;

		if (Negative(draft.Before) || Negative(draft.During) || Negative(draft.Recovery) || Negative(draft.FirstFresh))
			return result;

		result.Rolling = new double[121];
		for (var end = 60; end <= 180; end++)
		{
			var window = new double[60];
			for (var offset = 0; offset < 60; offset++)
				window[offset] = result.Outage[end - 60 + offset];

			Array.Sort(window);
			result.Rolling[end - 60] = Median(window);
		}

		result.HealthyMedian = Median(result.Healthy.Select(value => (double)value).ToArray());
		result.MaximumAdditional = result.Rolling.Max() - result.HealthyMedian;
		result.AdditionalExceeded = result.MaximumAdditional > 134_217_728d;
		result.Minute2 = result.Rolling[60];
		result.Minute3 = result.Rolling[120];
		result.MinuteIncrease = result.Minute3 - result.Minute2;
		result.MinuteExceeded = result.MinuteIncrease > 4_194_304d;
		var slope = Plateau(result.Rolling);
		if (!IsFinite(slope.Slope))
		{
			result.ZeroDenominator = slope.ZeroDenominator;
			return result;
		}

		result.PlateauSlope = slope.Slope;
		result.PlateauExceeded = result.PlateauSlope > 524_288d;
		result.Complete = IsFinite(result.HealthyMedian) && IsFinite(result.MaximumAdditional) && IsFinite(result.MinuteIncrease);
		return result;
	}

	public static (double Mean, double Deviation, double Coefficient) Spread(IReadOnlyList<double> values)
	{
		var mean = values.Average();
		var squares = values.Sum(value => (value - mean) * (value - mean));
		var deviation = Math.Sqrt(squares / 2d);
		return (mean, deviation, deviation / mean * 100d);
	}

	public static double Median(IReadOnlyList<double> values)
	{
		var sorted = values.ToArray();
		Array.Sort(sorted);
		var count = sorted.Length;
		if (count == 0)
			return double.NaN;

		if (count % 2 == 1)
			return sorted[count / 2];

		return (sorted[count / 2 - 1] + sorted[count / 2]) / 2d;
	}

	public static double Median(IReadOnlyList<long> values) =>
		Median(values.Select(value => (double)value).ToArray());

	public static bool IsFinite(double value) =>
		!double.IsNaN(value) && !double.IsInfinity(value);

	static void DeriveRequests(ArmComputation arm)
	{
		if (arm.Requests.Length == 0)
		{
			arm.Broken = true;
			return;
		}

		for (var index = 0; index < arm.Requests.Length; index++)
		{
			var request = arm.Requests[index];
			if (request.DispatchOrdinal != index || request.CycleOrdinal != index % 10 || request.ElapsedMicroseconds <= 0 || request.HttpStatusCode is < 100 or > 599)
				arm.Broken = true;

			var expectedIdentity = WorkloadCatalog.RequestIdentity(request.CycleOrdinal);
			var expectedPayload = CanonicalJson.Sha256(WorkloadCatalog.Body(request.CycleOrdinal));
			if (!string.Equals(request.RequestIdentitySha256, expectedIdentity, StringComparison.Ordinal))
				arm.Broken = true;

			_ = expectedPayload;
		}

		if (arm.Requests.Select(request => request.DispatchOrdinal).Distinct().Count() != arm.Requests.Length)
			arm.Broken = true;

		arm.Successful = arm.Requests.Count(request => request.Success);
		arm.Failed = arm.Requests.Length - arm.Successful;
		if (arm.Successful >= 1)
			arm.Primary = Percentile(arm.Requests.Where(request => request.Success).Select(request => request.ElapsedMicroseconds).ToArray());
	}

	static void DeriveMessages(ArmComputation arm)
	{
		if (arm.Messages.Length == 0)
		{
			arm.Broken = true;
			return;
		}

		var ordinals = new HashSet<int>();
		foreach (var message in arm.Messages)
		{
			if (message.MessageOrdinal < 0 || message.PublisherIndex != message.MessageOrdinal % 8 || message.PublisherIndex is < 0 or > 7)
				arm.Broken = true;

			if (message.CompletionOffsetMicroseconds < 0 || message.CompletionOffsetMicroseconds > arm.DurationMicroseconds)
				arm.Broken = true;

			if (!ordinals.Add(message.MessageOrdinal))
				arm.Broken = true;

			if (!string.Equals(message.PayloadIdentitySha256, WorkloadCatalog.PayloadIdentity(message.MessageOrdinal), StringComparison.Ordinal))
				arm.Broken = true;
		}

		arm.Successful = arm.Messages.Count(message => message.Acknowledged);
		arm.Failed = arm.Messages.Length - arm.Successful;
	}

	static double Percentile(long[] elapsed)
	{
		if (elapsed.Length == 0)
			return double.NaN;

		Array.Sort(elapsed);
		var rank = (int)Math.Ceiling(0.95d * elapsed.Length);
		return elapsed[rank - 1] / 1000d;
	}

	static (double Slope, bool ZeroDenominator) Plateau(double[] rolling)
	{
		const int count = 61;
		double xMean = 0;
		double yMean = 0;
		var y = new double[count];
		for (var index = 0; index < count; index++)
		{
			var x = index / 60d;
			y[index] = rolling[60 + index];
			xMean += x;
			yMean += y[index];
		}

		xMean /= count;
		yMean /= count;
		double numerator = 0;
		double denominator = 0;
		for (var index = 0; index < count; index++)
		{
			var x = index / 60d - xMean;
			numerator += x * (y[index] - yMean);
			denominator += x * x;
		}

		if (denominator == 0)
			return (double.NaN, true);

		return (numerator / denominator, false);
	}

	static RequestComputation[] SyntheticRequests(ArmDraft draft)
	{
		var requests = new RequestComputation[draft.ElapsedMicros.Length + draft.FailedCount];
		for (var index = 0; index < draft.ElapsedMicros.Length; index++)
		{
			requests[index] = new RequestComputation
			{
				DispatchOrdinal = index,
				CycleOrdinal = index % 10,
				RequestIdentitySha256 = WorkloadCatalog.RequestIdentity(index % 10),
				HttpStatusCode = 200,
				Success = true,
				ElapsedMicroseconds = draft.ElapsedMicros[index]
			};
		}

		for (var index = 0; index < draft.FailedCount; index++)
		{
			var ordinal = draft.ElapsedMicros.Length + index;
			requests[ordinal] = new RequestComputation
			{
				DispatchOrdinal = ordinal,
				CycleOrdinal = ordinal % 10,
				RequestIdentitySha256 = WorkloadCatalog.RequestIdentity(ordinal % 10),
				HttpStatusCode = 500,
				Success = false,
				ElapsedMicroseconds = 1_000
			};
		}

		return requests;
	}

	static RequestComputation[] FromRequests(RequestDraft[] drafts)
	{
		var requests = new RequestComputation[drafts.Length];
		for (var index = 0; index < drafts.Length; index++)
		{
			requests[index] = new RequestComputation
			{
				DispatchOrdinal = index,
				CycleOrdinal = index % 10,
				RequestIdentitySha256 = drafts[index].RequestIdentitySha256,
				HttpStatusCode = drafts[index].HttpStatusCode,
				Success = drafts[index].Success,
				ElapsedMicroseconds = drafts[index].ElapsedMicroseconds
			};
		}

		return requests;
	}

	static MessageComputation[] SyntheticMessages(ArmDraft draft)
	{
		var total = draft.AcknowledgedMessages + draft.FailedMessages;
		var messages = new MessageComputation[total];
		for (var index = 0; index < total; index++)
		{
			messages[index] = new MessageComputation
			{
				MessageOrdinal = index,
				PublisherIndex = index % 8,
				PayloadIdentitySha256 = WorkloadCatalog.PayloadIdentity(index),
				CompletionOffsetMicroseconds = 0,
				Acknowledged = index < draft.AcknowledgedMessages
			};
		}

		return messages;
	}

	static MessageComputation[] FromMessages(MessageDraft[] drafts)
	{
		var messages = new MessageComputation[drafts.Length];
		for (var index = 0; index < drafts.Length; index++)
		{
			var draft = drafts[index];
			messages[index] = new MessageComputation
			{
				MessageOrdinal = draft.MessageOrdinal,
				PublisherIndex = draft.MessageOrdinal % 8,
				PayloadIdentitySha256 = draft.PayloadIdentitySha256,
				CompletionOffsetMicroseconds = draft.CompletionOffsetMicroseconds,
				Acknowledged = draft.Acknowledged
			};
		}

		return messages.OrderBy(message => message.CompletionOffsetMicroseconds).ThenBy(message => message.MessageOrdinal).ToArray();
	}

	static long[] Filled(long value, int length)
	{
		var values = new long[length];
		Array.Fill(values, value);
		return values;
	}

	static bool Negative(ReceiptDraft receipt) =>
		receipt.Logs < 0 || receipt.Traces < 0 || receipt.Metrics < 0;
}
