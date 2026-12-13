using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Xunit;

namespace Monaco.Eng.Characterization.Tests;

[ExcludeFromCodeCoverage]
public sealed class CharacterizationEngineTests
{
	[Fact(DisplayName = "Quiet complete run is target-met with an empty reason list")]
	public void QuietCompleteRun_IsTargetMet()
	{
		var result = Result(ExecutionDraft.Quiet());

		result.Status.Should().Be("target-met");
		result.Reasons.Should().BeEmpty();
		CharacterizationEngine.Validate(result.Json).Should().BeEmpty();
		result.Root.GetProperty("result").TryGetProperty("workloads", out _).Should().BeTrue();
	}

	[Fact(DisplayName = "A crossed latency band is candidate-regression and only that band code")]
	public void BandCrossed_IsCandidateRegression()
	{
		var draft = Adjust(ExecutionDraft.Quiet(), r3: true, count: 2, enabled: static arm => arm with { ElapsedMicros = Five(5_300) });
		var result = Result(draft);

		result.Status.Should().Be("candidate-regression");
		result.Reasons.Should().Equal("primary_metric_band_exceeded");
	}

	[Fact(DisplayName = "R5 throughput loss uses disabled minus enabled and emits the primary band")]
	public void R5ThroughputLossUsesDisabledMinusEnabled()
	{
		var draft = Adjust(ExecutionDraft.Quiet(), r3: false, count: 3, enabled: static arm => arm with { AcknowledgedMessages = 90, CpuMicroseconds = 900_000, AllocatedBytes = 900_000 });
		var result = Result(draft);
		var delta = result.Root.GetProperty("result").GetProperty("workloads")[1].GetProperty("pairs")[0].GetProperty("deltas").GetProperty("primaryAdverseDeltaPercent").GetDouble();

		delta.Should().BeApproximately(10d, 0.000001d);
		result.Status.Should().Be("candidate-regression");
		result.Reasons.Should().Equal("primary_metric_band_exceeded");
	}

	[Fact(DisplayName = "CPU and allocation bands emit separate codes")]
	public void CpuAndAllocationBandsEmitSeparateCodes()
	{
		var cpu = Result(Adjust(ExecutionDraft.Quiet(), r3: true, count: 2, enabled: static arm => arm with { CpuMicroseconds = 1_200_000 }));
		var allocation = Result(Adjust(ExecutionDraft.Quiet(), r3: true, count: 2, enabled: static arm => arm with { AllocatedBytes = 1_200_000 }));

		cpu.Status.Should().Be("candidate-regression");
		cpu.Reasons.Should().Equal("cpu_band_exceeded");
		allocation.Status.Should().Be("candidate-regression");
		allocation.Reasons.Should().Equal("allocation_band_exceeded");
	}

	[Fact(DisplayName = "One adverse pair stays target-met and exactly two become candidate-regression")]
	public void OneAdversePairStaysTargetMetAndTwoBecomeCandidateRegression()
	{
		var one = Result(Adjust(ExecutionDraft.Quiet(), r3: true, count: 1, enabled: static arm => arm with { ElapsedMicros = Five(5_300) }));
		var two = Result(Adjust(ExecutionDraft.Quiet(), r3: true, count: 2, enabled: static arm => arm with { ElapsedMicros = Five(5_300) }));

		one.Status.Should().Be("target-met");
		one.Reasons.Should().BeEmpty();
		two.Status.Should().Be("candidate-regression");
		two.Root.GetProperty("result").GetProperty("dimensions")[0].GetProperty("adversePairCount").GetInt32().Should().Be(2);
	}

	[Fact(DisplayName = "Variability just over five percent is noisy on either arm and just under is not")]
	public void VariabilityJustOverFivePercentIsNoisyAndJustUnderIsNot()
	{
		var underDisabled = Spread(disabledMicros: 108_917, enabledMicros: 100_000);
		var overDisabled = Spread(disabledMicros: 108_918, enabledMicros: 100_000);
		var underEnabled = Spread(disabledMicros: 100_000, enabledMicros: 108_917);
		var overEnabled = Spread(disabledMicros: 100_000, enabledMicros: 108_918);

		underDisabled.Status.Should().Be("target-met");
		overDisabled.Status.Should().Be("noisy");
		overDisabled.Reasons.Should().Equal("variability_over_5_percent");
		underEnabled.Status.Should().Be("target-met");
		overEnabled.Status.Should().Be("noisy");
		overEnabled.Reasons.Should().Equal("variability_over_5_percent");
	}

	[Fact(DisplayName = "A noisy arm omits band codes even when a band is crossed")]
	public void NoisyArm_OmitsBandCodes()
	{
		var draft = Adjust(ExecutionDraft.Quiet(), r3: true, count: 3, enabled: static arm => arm with { ElapsedMicros = Five(200_000) });
		draft = ReplaceDisabled(draft, pairIndex: 3, static arm => arm with { ElapsedMicros = Five(108_918) });
		var result = Result(draft);

		result.Status.Should().Be("noisy");
		result.Reasons.Should().Equal("variability_over_5_percent");
	}

	[Fact(DisplayName = "Nearest-rank p95 is not the mean")]
	public void NearestRankP95IsNotTheMean()
	{
		var primary = Result(ExecutionDraft.Quiet()).Root.GetProperty("result").GetProperty("workloads")[0].GetProperty("pairs")[0].GetProperty("arms")[0].GetProperty("measurements").GetProperty("primaryMetricValue").GetDouble();

		primary.Should().BeApproximately(5d, 0.000001d);
		primary.Should().NotBeApproximately(3d, 0.000001d);
	}

	[Fact(DisplayName = "Steady RSS median uses the final 60 of 120 samples")]
	public void SteadyRssMedianIsFinal60Of120Samples()
	{
		var samples = new long[120];
		Array.Fill(samples, 10, 0, 60);
		Array.Fill(samples, 100, 60, 30);
		Array.Fill(samples, 500, 90, 30);
		var draft = MapArms(ExecutionDraft.Quiet(), r3: true, static (_, arm) => arm, samples);
		var median = Result(draft).Root.GetProperty("result").GetProperty("workloads")[0].GetProperty("pairs")[0].GetProperty("arms")[0].GetProperty("measurements").GetProperty("steadyRssMedianBytes").GetDouble();

		median.Should().BeApproximately(300d, 0.000001d);
	}

	[Fact(DisplayName = "The RSS band requires both the percent and the 64 MiB conjunct")]
	public void RssBandRequiresPercentAndBytes()
	{
		var percentOnly = Result(Adjust(ExecutionDraft.Quiet(), r3: true, count: 2, enabled: static arm => arm with { RssValue = 150_000_000 }, disabled: static arm => arm with { RssValue = 100_000_000 }));
		var both = Result(Adjust(ExecutionDraft.Quiet(), r3: true, count: 2, enabled: static arm => arm with { RssValue = 180_000_000 }, disabled: static arm => arm with { RssValue = 100_000_000 }));

		percentOnly.Status.Should().Be("target-met");
		percentOnly.Root.GetProperty("result").GetProperty("dimensions")[6].GetProperty("bandExceeded").GetBoolean().Should().BeFalse();
		both.Status.Should().Be("candidate-regression");
		both.Reasons.Should().Equal("rss_band_exceeded");
	}

	[Fact(DisplayName = "One missing R3 latency is invalid, keeps the other completed pairs, and fabricates no measurement")]
	public void IncompleteR3Latency_IsInvalid()
	{
		var draft = MarkMissing(ExecutionDraft.Quiet(), r3: true, pairIndex: 1);
		var result = Result(draft);

		result.Status.Should().Be("invalid");
		result.Phase.Should().Be("r3");
		result.Reasons.Should().Equal("measurement_missing_or_nonfinite", "pair_count_or_order_invalid");
		result.Root.GetProperty("result").TryGetProperty("workloads", out _).Should().BeFalse();
		result.CompletedPairs.Should().NotContain(pair => pair.EndsWith(".R3.1", StringComparison.Ordinal));
		result.CompletedPairs.Should().Contain(pair => pair.EndsWith(".R3.2", StringComparison.Ordinal));
	}

	[Fact(DisplayName = "Binary drift plus a missing R3 latency keeps the earliest phase and both codes")]
	public void Schema13_BinaryDriftPlusMissingLatency()
	{
		var draft = MarkMissing(ExecutionDraft.Quiet(), r3: true, pairIndex: 1) with { BinaryDrift = true };
		var result = Result(draft);

		result.Phase.Should().Be("r3");
		result.Reasons.Should().Equal("binary_or_commit_drift", "measurement_missing_or_nonfinite", "pair_count_or_order_invalid");
	}

	[Fact(DisplayName = "Setup workload drift plus an incomplete outage uses phase setup")]
	public void Schema13_SetupDriftPlusIncompleteOutage()
	{
		var draft = ExecutionDraft.Quiet() with
		{
			SetupWorkloadDrift = true,
			R3Outage = new OutageDraft { Incomplete = true },
			R5Outage = new OutageDraft { Incomplete = true }
		};
		var result = Result(draft);

		result.Phase.Should().Be("setup");
		result.Reasons.Should().Equal("outage_measurement_incomplete", "workload_definition_drift");
	}

	[Fact(DisplayName = "A false business invariant retains completed ids and uses phase validation")]
	public void Schema13_FalseInvariantRetainsCompletedIds()
	{
		var result = Result(ExecutionDraft.Quiet() with { BusinessResultsEqual = false });
		var evidence = result.Root.GetProperty("result").GetProperty("availableEvidence");

		result.Phase.Should().Be("validation");
		result.Reasons.Should().Equal("business_invariant_failed");
		evidence.GetProperty("completedPairIds").GetArrayLength().Should().Be(6);
		Strings(evidence.GetProperty("completedWorkloadIds")).Should().Equal("R3", "R5");
		Strings(evidence.GetProperty("completedOutageWorkloadIds")).Should().Equal("R3", "R5");
	}

	[Fact(DisplayName = "A zero disabled RSS denominator emits zero_denominator and the pair code")]
	public void Schema13_ZeroDenominator()
	{
		var pairs = ExecutionDraft.Pairs();
		pairs[0] = new PairDraft(pairs[0].First with { RssValue = 0 }, pairs[0].Second);
		var result = Result(ExecutionDraft.Quiet() with { R3Pairs = pairs });

		result.Phase.Should().Be("r3");
		result.Reasons.Should().Equal("pair_count_or_order_invalid", "zero_denominator");
	}

	[Fact(DisplayName = "Missing, unsorted, unknown, and incorrect assignment fields are rejected")]
	public void Schema13_RejectsBadCodesPhaseAndCompletionArrays()
	{
		var draft = MarkMissing(ExecutionDraft.Quiet(), r3: true, pairIndex: 1);
		var json = CharacterizationEngine.Classify(draft);
		var node = JsonNode.Parse(json)!;
		node["result"]!["failurePhase"] = "validation";
		CharacterizationEngine.Validate(node.ToJsonString(), draft).Should().NotBeEmpty();

		var unknown = JsonNode.Parse(json)!;
		unknown["result"]!["reasonCodes"] = new JsonArray("not_a_code");
		CharacterizationEngine.Validate(unknown.ToJsonString()).Should().NotBeEmpty();

		var unsorted = JsonNode.Parse(json)!;
		unsorted["result"]!["reasonCodes"] = new JsonArray("pair_count_or_order_invalid", "measurement_missing_or_nonfinite");
		CharacterizationEngine.Validate(unsorted.ToJsonString()).Should().NotBeEmpty();

		var pairs = JsonNode.Parse(json)!;
		pairs["result"]!["availableEvidence"]!["completedPairIds"]!.AsArray().Add("extra");
		CharacterizationEngine.Validate(pairs.ToJsonString(), draft).Should().NotBeEmpty();
		CharacterizationEngine.Validate("{").Should().NotBeEmpty();
		CharacterizationEngine.Validate(null).Should().NotBeEmpty();
	}

	[Fact(DisplayName = "A tampered complete file fails file-only publish")]
	public void TamperedCompleteFileFailsFileOnlyPublish()
	{
		var node = JsonNode.Parse(CharacterizationEngine.Classify(ExecutionDraft.Quiet()))!;
		node["result"]!["dimensions"]![0]!["medianAdverseDeltaPercent"] = 12;
		var path = Path.Combine(Path.GetTempPath(), "monaco-characterization-" + Guid.NewGuid().ToString("N") + ".json");

		CharacterizationEngine.Publish(node.ToJsonString(), path).Should().NotBeEmpty();
		File.Exists(path).Should().BeFalse();
	}

	[Fact(DisplayName = "Manual dispatch forces an empty trend")]
	public void WorkflowDispatch_IgnoresPriors()
	{
		var prior = Candidate("2026-03-01T00:00:00.000Z", 7, latency: true, cpu: false);
		var result = Result(ExecutionDraft.Quiet() with { Priors = [prior, prior] });
		var trend = result.Root.GetProperty("result").GetProperty("trend");

		trend.GetProperty("threeRunInvestigationTriggered").GetBoolean().Should().BeFalse();
		trend.GetProperty("comparablePriorArtifacts").GetArrayLength().Should().Be(0);
		trend.GetProperty("triggeredDimensions").GetArrayLength().Should().Be(0);
	}

	[Fact(DisplayName = "A different key, a noisy prior, and an unshared dimension do not widen the intersection")]
	public void DifferentComparabilityKeyAndNoisyPriorDoNotTrigger()
	{
		var current = Schedule(latency: true, cpu: true, noisy: false, when: "2026-04-01T00:00:00.000Z", runId: 9);
		var shared = Candidate("2026-03-01T00:00:00.000Z", 8, latency: true, cpu: true);
		var latencyOnly = Candidate("2026-02-01T00:00:00.000Z", 7, latency: true, cpu: false);
		var otherKey = Candidate("2026-03-15T00:00:00.000Z", 11, image: "ubuntu-22.04", latency: true, cpu: true);
		var noisy = Candidate("2026-01-15T00:00:00.000Z", 12, latency: true, cpu: true, noisy: true);
		var draft = current with { Priors = [otherKey, noisy, shared, latencyOnly] };
		var trend = Result(draft).Root.GetProperty("result").GetProperty("trend");

		trend.GetProperty("threeRunInvestigationTriggered").GetBoolean().Should().BeTrue();
		Strings(trend.GetProperty("triggeredDimensions")).Should().Equal("r3_api_p95_latency");
		trend.GetProperty("comparablePriorArtifacts").EnumerateArray().Select(item => item.GetProperty("runId").GetInt64()).Should().Equal(7L, 8L);
	}

	[Fact(DisplayName = "Three comparable priors keep the two newest")]
	public void TwoNewestOfThreePriorsAreKept()
	{
		var oldest = Candidate("2026-01-01T00:00:00.000Z", 1, latency: false, cpu: true);
		var middle = Candidate("2026-02-01T00:00:00.000Z", 2, latency: true, cpu: false);
		var newest = Candidate("2026-03-01T00:00:00.000Z", 3, latency: true, cpu: false);
		var draft = Schedule(latency: true, cpu: false, noisy: false, when: "2026-04-01T00:00:00.000Z", runId: 4) with { Priors = [oldest, newest, middle] };
		var priors = Result(draft).Root.GetProperty("result").GetProperty("trend").GetProperty("comparablePriorArtifacts");

		priors.EnumerateArray().Select(item => item.GetProperty("runId").GetInt64()).Should().Equal(2L, 3L);
	}

	[Fact(DisplayName = "A repeated prior SHA does not count as two artifacts")]
	public void DuplicatePriorShaDoesNotTrigger()
	{
		var prior = Candidate("2026-03-01T00:00:00.000Z", 5, latency: true, cpu: false);
		var draft = Schedule(latency: true, cpu: false, noisy: false, when: "2026-04-01T00:00:00.000Z", runId: 6) with { Priors = [prior, prior] };

		Result(draft).Root.GetProperty("result").GetProperty("trend").GetProperty("threeRunInvestigationTriggered").GetBoolean().Should().BeFalse();
	}

	[Fact(DisplayName = "An R5-only failure uses phase r5")]
	public void R5OnlyFailureUsesPhaseR5()
	{
		var result = Result(MarkMissing(ExecutionDraft.Quiet(), r3: false, pairIndex: 1));

		result.Phase.Should().Be("r5");
		result.Reasons.Should().Equal("measurement_missing_or_nonfinite", "pair_count_or_order_invalid");
	}

	[Fact(DisplayName = "A rising outage sets the advisory flags without changing target-met")]
	public void RisingOutageSetsAdvisoryFlagsWithoutChangingTargetMet()
	{
		var samples = new long[180];
		Array.Fill(samples, 1_000_000, 0, 120);
		Array.Fill(samples, 201_000_000, 120, 60);
		var draft = ExecutionDraft.Quiet() with { R3Outage = new OutageDraft { OutageRss = samples } };
		var result = Result(draft);
		var outage = result.Root.GetProperty("result").GetProperty("outageObservations")[0];

		result.Status.Should().Be("target-met");
		outage.GetProperty("minute2RollingMedianBytes").GetDouble().Should().BeApproximately(1_000_000d, 0.000001d);
		outage.GetProperty("minute3RollingMedianBytes").GetDouble().Should().BeApproximately(201_000_000d, 0.000001d);
		outage.GetProperty("plateauSlopeInvestigationExceeded").GetBoolean().Should().BeTrue();
		outage.GetProperty("minute2To3InvestigationExceeded").GetBoolean().Should().BeTrue();
		outage.GetProperty("additionalRssInvestigationExceeded").GetBoolean().Should().BeTrue();
	}

	[Fact(DisplayName = "Even pair indexes run enabled then disabled")]
	public void EvenPairsAreEnabledThenDisabled()
	{
		var pairs = Result(ExecutionDraft.Quiet()).Root.GetProperty("result").GetProperty("workloads")[0].GetProperty("pairs");

		pairs[1].GetProperty("pairIndex").GetInt32().Should().Be(2);
		pairs[1].GetProperty("order").GetString().Should().Be("enabled_then_disabled");
		pairs[1].GetProperty("arms")[0].GetProperty("mode").GetString().Should().Be("telemetry_enabled");
		pairs[0].GetProperty("order").GetString().Should().Be("disabled_then_enabled");
	}

	[Fact(DisplayName = "A swapped even pair is pair-order invalid")]
	public void SwappedEvenPair_IsInvalid()
	{
		var pairs = ExecutionDraft.Pairs();
		pairs[1] = new PairDraft(pairs[1].Second, pairs[1].First);
		var result = Result(ExecutionDraft.Quiet() with { R3Pairs = pairs });

		result.Status.Should().Be("invalid");
		result.Phase.Should().Be("r3");
		result.Reasons.Should().Contain("pair_count_or_order_invalid");
	}

	[Fact(DisplayName = "Schema clocks stay at the normative durations")]
	public void SchemaClocksStayNormative()
	{
		var plan = Result(ExecutionDraft.Quiet()).Root.GetProperty("runPlan");

		CharacterizationEngine.R3WarmupSeconds.Should().Be(60);
		CharacterizationEngine.MeasurementSeconds.Should().Be(120);
		CharacterizationEngine.R5WarmupMessages.Should().Be(200);
		CharacterizationEngine.R5BacklogMessages.Should().Be(2000);
		CharacterizationEngine.HealthyReferenceSeconds.Should().Be(60);
		CharacterizationEngine.OutageSeconds.Should().Be(180);
		plan.GetProperty("r3").GetProperty("definitionVersion").GetString().Should().Be("r3/v2");
		plan.GetProperty("r3").GetProperty("warmupSeconds").GetInt32().Should().Be(60);
		plan.GetProperty("r3").GetProperty("measurementSeconds").GetInt32().Should().Be(120);
		plan.GetProperty("r5").GetProperty("definitionVersion").GetString().Should().Be("r5/v2");
		plan.GetProperty("r5").GetProperty("warmupMessages").GetInt32().Should().Be(200);
		plan.GetProperty("r5").GetProperty("measurementBacklogMessages").GetInt32().Should().Be(2000);
		plan.GetProperty("r5").GetProperty("measurementSeconds").GetInt32().Should().Be(120);
	}

	[Fact(DisplayName = "The schema example is accepted and its canonical hashes are checked")]
	public void SchemaExampleHashesMatch()
	{
		var example = ReadSchemaExample();
		CharacterizationEngine.Validate(example).Should().BeEmpty();
		var node = JsonNode.Parse(example)!;
		var hash = node["runPlan"]!["r3"]!["requestCycleSha256"]!.GetValue<string>();
		node["runPlan"]!["r3"]!["requestCycleSha256"] = new string('0', 64);
		CharacterizationEngine.Validate(node.ToJsonString()).Should().NotBeEmpty();
		hash.Should().Be("d3b5dfdd5035cc685f12a967f4334c32e214ce3bf21dcba04a2938539a427edb");
	}

	[Fact(DisplayName = "The job summary names the artifact and states it is not release authority")]
	public void Summary_NamesArtifactAndAdvisorySentence()
	{
		var summary = CharacterizationEngine.Summarize(CharacterizationEngine.Classify(ExecutionDraft.Quiet()));

		summary.Should().Contain(CharacterizationEngine.AdvisorySentence);
		summary.Should().Contain(CharacterizationEngine.ArtifactName);
		summary.Should().Contain("target-met");
	}

	[Fact(DisplayName = "The workflow is manual and release publication does not run it")]
	public void WorkflowIsDispatchOnlyAndReleaseIsUntouched()
	{
		var workflow = File.ReadAllText(FindRepoFile(Path.Combine(".github", "workflows", "observability-characterization.yml")));
		var release = File.ReadAllText(FindRepoFile(Path.Combine(".github", "workflows", "release.yml")));

		workflow.Should().Contain("workflow_dispatch:");
		workflow.Should().Contain("runs-on: ubuntu-24.04");
		workflow.Should().Contain("timeout-minutes: 360");
		workflow.Should().Contain("name: observability-characterization-v1");
		workflow.Should().Contain("contents: read");
		workflow.Should().Contain("actions: write");
		workflow.Should().NotContain("pull_request:");
		workflow.Should().NotContain("schedule:");
		workflow.Should().NotContain("\n  push:");
		var onKeys = WorkflowOnKeys(workflow);
		onKeys.Should().Equal("workflow_dispatch");
		foreach (var key in new[] { "release", "workflow_run", "workflow_call", "push", "pull_request", "schedule" })
			onKeys.Should().NotContain(key);

		release.Should().NotContain("observability-characterization");
	}

	static RunResult Spread(long disabledMicros, long enabledMicros)
	{
		var source = ExecutionDraft.Quiet().R3Pairs!;
		var pairs = new PairDraft[3];
		for (var index = 0; index < pairs.Length; index++)
		{
			var elapsed = index == 2 ? disabledMicros : 100_000;
			var enabledElapsed = index == 2 ? enabledMicros : 100_000;
			var first = source[index].First;
			var second = source[index].Second;
			first = first.Enabled ? first with { ElapsedMicros = Five(enabledElapsed) } : first with { ElapsedMicros = Five(elapsed) };
			second = second.Enabled ? second with { ElapsedMicros = Five(enabledElapsed) } : second with { ElapsedMicros = Five(elapsed) };
			pairs[index] = new PairDraft(first, second);
		}

		return Result(ExecutionDraft.Quiet() with { R3Pairs = pairs });
	}

	static ExecutionDraft Schedule(bool latency, bool cpu, bool noisy, string when, long runId) =>
		CandidateDraft(when, runId, image: null, latency, cpu, noisy);

	static string Candidate(string when, long runId, bool latency, bool cpu, string? image = null, bool noisy = false) =>
		CharacterizationEngine.Classify(CandidateDraft(when, runId, image, latency, cpu, noisy));

	static ExecutionDraft CandidateDraft(string when, long runId, string? image, bool latency, bool cpu, bool noisy)
	{
		var draft = ExecutionDraft.Quiet() with
		{
			EventName = "schedule",
			GeneratedAtUtc = when,
			RunId = runId,
			RunnerImage = image ?? "ubuntu-24.04"
		};
		if (latency)
			draft = Adjust(draft, r3: true, count: 2, enabled: static arm => arm with { ElapsedMicros = Five(5_300) });

		if (cpu)
			draft = Adjust(draft, r3: true, count: 2, enabled: static arm => arm with { CpuMicroseconds = 2_000_000 });

		if (noisy)
			draft = ReplaceDisabled(draft, 3, static arm => arm with { ElapsedMicros = Five(108_918) });

		return draft;
	}

	static ExecutionDraft Adjust(ExecutionDraft draft, bool r3, int count, Func<ArmDraft, ArmDraft> enabled, Func<ArmDraft, ArmDraft>? disabled = null)
	{
		var source = (r3 ? draft.R3Pairs : draft.R5Pairs)!;
		var pairs = new PairDraft[3];
		for (var index = 0; index < 3; index++)
		{
			var first = source[index].First;
			var second = source[index].Second;
			if (index < count)
			{
				if (first.Enabled)
					first = enabled(first);
				else
					second = enabled(second);

				if (disabled is not null)
				{
					if (!first.Enabled)
						first = disabled(first);
					else
						second = disabled(second);
				}
			}

			pairs[index] = new PairDraft(first, second);
		}

		return r3 ? draft with { R3Pairs = pairs } : draft with { R5Pairs = pairs };
	}

	static ExecutionDraft ReplaceDisabled(ExecutionDraft draft, int pairIndex, Func<ArmDraft, ArmDraft> map) =>
		Replace(draft, pairIndex, map, enabled: false);

	static ExecutionDraft ReplaceEnabled(ExecutionDraft draft, int pairIndex, Func<ArmDraft, ArmDraft> map) =>
		Replace(draft, pairIndex, map, enabled: true);

	static ExecutionDraft Replace(ExecutionDraft draft, int pairIndex, Func<ArmDraft, ArmDraft> map, bool enabled)
	{
		var pairs = draft.R3Pairs!.ToArray();
		var pair = pairs[pairIndex - 1];
		pairs[pairIndex - 1] = enabled
			? new PairDraft(pair.First.Enabled ? map(pair.First) : pair.First, pair.Second.Enabled ? map(pair.Second) : pair.Second)
			: new PairDraft(pair.First.Enabled ? pair.First : map(pair.First), pair.Second.Enabled ? pair.Second : map(pair.Second));
		return draft with { R3Pairs = pairs };
	}

	static ExecutionDraft MapArms(ExecutionDraft draft, bool r3, Func<int, ArmDraft, ArmDraft> map, long[] samples)
	{
		var source = (r3 ? draft.R3Pairs : draft.R5Pairs)!;
		var pairs = new PairDraft[3];
		for (var index = 0; index < 3; index++)
			pairs[index] = new PairDraft(source[index].First with { RssSamples = samples }, source[index].Second with { RssSamples = samples });

		return r3 ? draft with { R3Pairs = pairs } : draft with { R5Pairs = pairs };
	}

	static ExecutionDraft MarkMissing(ExecutionDraft draft, bool r3, int pairIndex)
	{
		var source = (r3 ? draft.R3Pairs : draft.R5Pairs)!;
		var pairs = source.ToArray();
		var pair = pairs[pairIndex - 1];
		pairs[pairIndex - 1] = new PairDraft(pair.First with { MissingMeasurement = true }, pair.Second);
		return r3 ? draft with { R3Pairs = pairs } : draft with { R5Pairs = pairs };
	}

	static long[] Five(long value) => [value, value, value, value, value];

	static RunResult Result(ExecutionDraft draft)
	{
		var json = CharacterizationEngine.Classify(draft);
		using var document = JsonDocument.Parse(json);
		var result = document.RootElement.GetProperty("result");
		return new RunResult(json, document.RootElement.Clone(), result.GetProperty("status").GetString()!, result.TryGetProperty("failurePhase", out var phase) ? phase.GetString() : null, Strings(result.GetProperty("reasonCodes")), result.TryGetProperty("availableEvidence", out var evidence) ? Strings(evidence.GetProperty("completedPairIds")) : []);
	}

	static IReadOnlyList<string> Strings(JsonElement array) =>
		array.EnumerateArray().Select(item => item.GetString()!).ToArray();

	static string ReadSchemaExample()
	{
		var text = File.ReadAllText(FindUp("_bmad-output", "initiative-opentelemetry-observability", "architecture-Monaco-2026-07-19", "TIER2-EVIDENCE-SCHEMA.md"));
		var marker = text.IndexOf("```json", text.IndexOf("## 12.", StringComparison.Ordinal), StringComparison.Ordinal);
		var start = text.IndexOf('\n', marker) + 1;
		var end = text.IndexOf("```", start, StringComparison.Ordinal);
		return text[start..end].Trim();
	}

	static IReadOnlyList<string> WorkflowOnKeys(string yaml)
	{
		var lines = yaml.Split('\n');
		var start = -1;
		var onIndent = 0;
		for (var index = 0; index < lines.Length; index++)
		{
			var line = lines[index].TrimEnd('\r', ' ', '\t');
			if (line.Length == 0 || line.TrimStart().StartsWith('#'))
				continue;

			var indent = line.Length - line.TrimStart().Length;
			var content = line.TrimStart();
			if (indent != 0 || !content.StartsWith("on:", StringComparison.Ordinal))
				continue;

			start = index;
			onIndent = indent;
			if (content.Length > "on:".Length)
				return [];

			break;
		}

		if (start < 0)
			return [];

		var keys = new List<string>();
		int? mapIndent = null;
		for (var index = start + 1; index < lines.Length; index++)
		{
			var line = lines[index].TrimEnd('\r');
			if (line.Trim().Length == 0 || line.TrimStart().StartsWith('#'))
				continue;

			var indent = line.Length - line.TrimStart().Length;
			if (indent <= onIndent)
				break;

			mapIndent ??= indent;
			if (indent != mapIndent)
				continue;

			var content = line.Trim();
			var colon = content.IndexOf(':');
			if (colon <= 0)
				continue;

			var key = content[..colon].Trim().Trim('\'', '"');
			if (key.Length > 0)
				keys.Add(key);
		}

		return keys;
	}

	static string FindRepoFile(string relative) =>
		FindUp(relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

	static string FindUp(params string[] relative)
	{
		foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
		{
			for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
			{
				var candidate = Path.Combine([dir.FullName, .. relative]);
				if (File.Exists(candidate))
					return candidate;
			}
		}

		throw new FileNotFoundException(string.Join(Path.DirectorySeparatorChar, relative));
	}

	sealed record RunResult(string Json, JsonElement Root, string Status, string? Phase, IReadOnlyList<string> Reasons, IReadOnlyList<string> CompletedPairs);
}
