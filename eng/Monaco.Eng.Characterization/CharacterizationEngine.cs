using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Monaco.Eng.Characterization;

public static partial class CharacterizationEngine
{
	public const string SchemaVersion = "monaco.observability.characterization/v1";
	public const string Repository = "onebeyond/monaco";
	public const string WorkflowFile = "monaco/.github/workflows/observability-characterization.yml";
	public const string ArtifactName = "observability-characterization-v1";
	public const string ArtifactFileName = "observability-characterization-v1.json";
	public const string AdvisorySentence = "Advisory evidence — not release authority.";
	public const int R3WarmupSeconds = 60;
	public const int MeasurementSeconds = 120;
	public const int R5WarmupMessages = 200;
	public const int R5BacklogMessages = 2000;
	public const int HealthyReferenceSeconds = 60;
	public const int OutageSeconds = 180;
	public static string SqlServerImage => ReadSqlServerImage();

	static readonly string[] DimensionNames =
	[
		"r3_api_p95_latency",
		"r5_worker_throughput",
		"r3_cpu_per_work",
		"r5_cpu_per_work",
		"r3_allocation_per_work",
		"r5_allocation_per_work",
		"r3_steady_rss",
		"r5_steady_rss"
	];

	static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

	public static string Classify(ExecutionDraft draft)
	{
		var plan = WorkloadCatalog.RunPlan(draft.SetupWorkloadDrift);
		var r3 = PlanPairs(draft.R3Pairs, worker: false);
		var r5 = PlanPairs(draft.R5Pairs, worker: true);
		var r3Outage = EvidenceMath.Outage(draft.R3Outage);
		var r5Outage = EvidenceMath.Outage(draft.R5Outage);
		var reasons = new SortedSet<string>(StringComparer.Ordinal);
		var phases = new List<string>();
		var r3Slots = SlotProblems(r3, out var r3Measurement, out var r3Zero);
		var r5Slots = SlotProblems(r5, out var r5Measurement, out var r5Zero);
		if (draft.SetupWorkloadDrift || draft.ExecutedWorkloadDrift)
		{
			reasons.Add("workload_definition_drift");
			phases.Add(draft.SetupWorkloadDrift ? "setup" : "r3");
		}

		if (draft.BinaryDrift)
		{
			reasons.Add("binary_or_commit_drift");
			phases.Add("validation");
		}

		if (r3Measurement || r5Measurement)
		{
			reasons.Add("measurement_missing_or_nonfinite");
			phases.Add(r3Measurement ? "r3" : "r5");
		}

		if (r3Slots || r5Slots)
		{
			reasons.Add("pair_count_or_order_invalid");
			phases.Add(r3Slots ? "r3" : "r5");
		}

		if (!r3Outage.Complete || !r5Outage.Complete)
		{
			reasons.Add("outage_measurement_incomplete");
			phases.Add("outage");
		}

		if (r3Zero || r5Zero || r3Outage.ZeroDenominator || r5Outage.ZeroDenominator)
		{
			reasons.Add("zero_denominator");
			phases.Add("derivation");
		}

		if (draft.InvariantsEvaluated && !InvariantsHold(draft, r3Outage, r5Outage))
		{
			reasons.Add("business_invariant_failed");
			phases.Add("validation");
		}

		var subjectReady = SubjectReady(draft);
		var environmentReady = EnvironmentReady(draft);
		if (!subjectReady || !environmentReady)
		{
			reasons.Add("measurement_missing_or_nonfinite");
			phases.Add("r3");
		}

		var completedPairs = CompletedPairs(draft, r3, r5);
		var completedWorkloads = CompletedWorkloads(r3, r5, completedPairs);
		var completedOutages = new List<string>();
		if (r3Outage.Complete)
			completedOutages.Add("R3");
		if (r5Outage.Complete)
			completedOutages.Add("R5");

		var root = Envelope(draft, plan);
		if (reasons.Count > 0)
		{
			root["result"] = InvalidResult(draft, reasons, phases, subjectReady, environmentReady, completedPairs, completedWorkloads, completedOutages);
			return root.ToJsonString(Json);
		}

		var (status, codes, dimensions, trend) = CompleteClassification(draft, plan, r3, r5);
		root["result"] = CompleteResult(draft, plan, r3, r5, r3Outage, r5Outage, status, codes, dimensions, trend);
		return root.ToJsonString(Json);
	}

	public static IReadOnlyList<string> Publish(string? json, string path)
	{
		var errors = Validate(json);
		if (errors.Count > 0)
			return errors;

		var directory = Path.GetDirectoryName(Path.GetFullPath(path));
		if (!string.IsNullOrEmpty(directory))
			Directory.CreateDirectory(directory);

		File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
		return [];
	}

	static PairComputation[] PlanPairs(PairDraft[]? drafts, bool worker)
	{
		var pairs = new PairComputation[3];
		for (var index = 0; index < 3; index++)
			pairs[index] = EvidenceMath.Pair(drafts is not null && index < drafts.Length ? drafts[index] : null, index + 1, worker);

		return pairs;
	}

	static bool SlotProblems(PairComputation[] pairs, out bool measurement, out bool zero)
	{
		measurement = false;
		zero = false;
		var count = false;
		foreach (var pair in pairs)
		{
			if (!pair.Complete)
				count = true;

			zero |= pair.ZeroDenominator || pair.First.ZeroDenominator || pair.Second.ZeroDenominator;
			if (!pair.Present || pair.First.Broken || pair.Second.Broken)
				measurement = true;
		}

		return count;
	}

	static bool InvariantsHold(ExecutionDraft draft, OutageComputation r3, OutageComputation r5)
	{
		var core = draft.SameCommitAndBinaries &&
				   draft.SameBusinessCode &&
				   draft.SameWorkloadSequence &&
				   draft.ResetPerArm &&
				   draft.BusinessResultsEqual &&
				   draft.PersistenceStampsEqual &&
				   draft.CustomMetricRecordingEqual &&
				   draft.MessageCompletionEqual &&
				   draft.EnabledSignalsHealthy &&
				   draft.DisabledTelemetry &&
				   draft.OutageBusinessUnaffected &&
				   draft.OutageRecovered;
		if (!core || !r3.Complete || !r5.Complete)
			return core;

		var telemetryFailures = draft.R3Outage!.BusinessFailedBecauseOfTelemetryCount + draft.R5Outage!.BusinessFailedBecauseOfTelemetryCount;
		var restarts = draft.R3Outage.RuntimeHostRestartCount + draft.R5Outage.RuntimeHostRestartCount;
		return telemetryFailures == 0 && restarts == 0;
	}

	static List<string> CompletedPairs(ExecutionDraft draft, PairComputation[] r3, PairComputation[] r5)
	{
		var identity = draft.RunId.ToString(CultureInfo.InvariantCulture) + "." + draft.RunAttempt.ToString(CultureInfo.InvariantCulture);
		var ids = new List<string>();
		foreach (var pair in r3.Where(pair => pair.Complete))
			ids.Add(identity + ".R3." + pair.Index.ToString(CultureInfo.InvariantCulture));
		foreach (var pair in r5.Where(pair => pair.Complete))
			ids.Add(identity + ".R5." + pair.Index.ToString(CultureInfo.InvariantCulture));

		return ids;
	}

	static List<string> CompletedWorkloads(PairComputation[] r3, PairComputation[] r5, List<string> completedPairs)
	{
		var workloads = new List<string>();
		if (r3.All(pair => pair.Complete) && SpreadOk(r3))
			workloads.Add("R3");
		if (r5.All(pair => pair.Complete) && SpreadOk(r5))
			workloads.Add("R5");

		_ = completedPairs;
		return workloads;
	}

	static bool SpreadOk(PairComputation[] pairs)
	{
		var disabled = EvidenceMath.Spread(pairs.Select(pair => pair.Disabled!.Primary).ToArray());
		var enabled = EvidenceMath.Spread(pairs.Select(pair => pair.Enabled!.Primary).ToArray());
		return disabled.Mean > 0 && enabled.Mean > 0 && EvidenceMath.IsFinite(disabled.Coefficient) && EvidenceMath.IsFinite(enabled.Coefficient);
	}

	static JsonObject Envelope(ExecutionDraft draft, JsonObject plan) =>
		new()
		{
			["schemaVersion"] = SchemaVersion,
			["generatedAtUtc"] = draft.GeneratedAtUtc,
			["workflow"] = Workflow(draft),
			["runPlan"] = plan
		};

	static JsonObject Workflow(ExecutionDraft draft) =>
		new()
		{
			["repository"] = Repository,
			["workflowFile"] = WorkflowFile,
			["runId"] = draft.RunId,
			["runAttempt"] = draft.RunAttempt,
			["artifactIdentity"] = ArtifactIdentity(draft),
			["event"] = draft.EventName,
			["ref"] = draft.RefName,
			["commitSha"] = draft.CommitSha
		};

	static string ArtifactIdentity(ExecutionDraft draft) =>
		draft.RunId.ToString(CultureInfo.InvariantCulture) + "." + draft.RunAttempt.ToString(CultureInfo.InvariantCulture);

	static JsonObject InvalidResult(ExecutionDraft draft,
									SortedSet<string> reasons,
									List<string> phases,
									bool subjectReady,
									bool environmentReady,
									List<string> pairs,
									List<string> workloads,
									List<string> outages)
	{
		var phase = phases.OrderBy(PhaseRank).First();
		return new JsonObject
		{
			["status"] = "invalid",
			["reasonCodes"] = Strings(reasons),
			["failurePhase"] = phase,
			["completedAtUtc"] = draft.CompletedAtUtc,
			["availableEvidence"] = new JsonObject
			{
				["subjectSnapshots"] = subjectReady ? new JsonArray(Subject(draft)) : new JsonArray(),
				["environmentSnapshots"] = environmentReady ? new JsonArray(Environment(draft)) : new JsonArray(),
				["completedPairIds"] = Strings(pairs),
				["completedWorkloadIds"] = Strings(workloads),
				["completedOutageWorkloadIds"] = Strings(outages)
			}
		};
	}

	static int PhaseRank(string phase) =>
		phase switch
		{
			"setup" => 0,
			"r3" => 1,
			"r5" => 2,
			"outage" => 3,
			"derivation" => 4,
			_ => 5
		};

	static (string Status, JsonArray Codes, JsonArray Dimensions, JsonObject Trend) CompleteClassification(ExecutionDraft draft,
																										 JsonObject plan,
																										 PairComputation[] r3,
																										 PairComputation[] r5)
	{
		var dimensions = Dimensions(r3, r5);
		var r3Spread = SpreadNode("R3", r3);
		var r5Spread = SpreadNode("R5", r5);
		var noisy = r3Spread.Noisy || r5Spread.Noisy;
		var candidate = dimensions.Any(item => item.Candidate);
		var status = noisy ? "noisy" : candidate ? "candidate-regression" : "target-met";
		var codes = new SortedSet<string>(StringComparer.Ordinal);
		if (noisy)
			codes.Add("variability_over_5_percent");
		else if (candidate)
		{
			if (dimensions.Any(item => item.Candidate && item.Name is "r3_allocation_per_work" or "r5_allocation_per_work"))
				codes.Add("allocation_band_exceeded");
			if (dimensions.Any(item => item.Candidate && item.Name is "r3_cpu_per_work" or "r5_cpu_per_work"))
				codes.Add("cpu_band_exceeded");
			if (dimensions.Any(item => item.Candidate && item.Name is "r3_api_p95_latency" or "r5_worker_throughput"))
				codes.Add("primary_metric_band_exceeded");
			if (dimensions.Any(item => item.Candidate && item.Name is "r3_steady_rss" or "r5_steady_rss"))
				codes.Add("rss_band_exceeded");
		}

		var trend = Trend(draft, plan, status, dimensions);
		return (status, Strings(codes), DimensionArray(dimensions), trend);
	}

	static JsonObject CompleteResult(ExecutionDraft draft,
									 JsonObject plan,
									 PairComputation[] r3,
									 PairComputation[] r5,
									 OutageComputation r3Outage,
									 OutageComputation r5Outage,
									 string status,
									 JsonArray codes,
									 JsonArray dimensions,
									 JsonObject trend)
	{
		var r3Hash = plan["r3"]!["workloadDefinitionSha256"]!.GetValue<string>();
		var r5Hash = plan["r5"]!["workloadDefinitionSha256"]!.GetValue<string>();
		return new JsonObject
		{
			["status"] = status,
			["reasonCodes"] = codes,
			["subject"] = Subject(draft),
			["environment"] = Environment(draft),
			["comparability"] = Comparability(draft, plan),
			["workloads"] = new JsonArray(Workload("R3", r3Hash, "api_p95_latency_ms", r3, draft), Workload("R5", r5Hash, "worker_throughput_messages_per_second", r5, draft)),
			["outageObservations"] = new JsonArray(OutageNode("R3", "api", r3Hash, r3Outage), OutageNode("R5", "worker", r5Hash, r5Outage)),
			["invariants"] = Invariants(),
			["dimensions"] = dimensions,
			["trend"] = trend
		};
	}

	static JsonObject Workload(string id, string hash, string metric, PairComputation[] pairs, ExecutionDraft draft)
	{
		var identity = ArtifactIdentity(draft);
		var array = new JsonArray();
		foreach (var pair in pairs)
			array.Add(PairNode(identity, id, pair));

		var spread = SpreadNode(id, pairs);
		return new JsonObject
		{
			["workloadId"] = id,
			["workloadDefinitionSha256"] = hash,
			["primaryMetric"] = metric,
			["pairs"] = array,
			["variability"] = spread.Node
		};
	}

	static JsonObject PairNode(string identity, string workload, PairComputation pair)
	{
		var pairId = identity + "." + workload + "." + pair.Index.ToString(CultureInfo.InvariantCulture);
		return new JsonObject
		{
			["pairIndex"] = pair.Index,
			["pairId"] = pairId,
			["order"] = pair.Order,
			["arms"] = new JsonArray(ArmNode(pairId, pair.First, 1, workload == "R5"), ArmNode(pairId, pair.Second, 2, workload == "R5")),
			["deltas"] = new JsonObject
			{
				["primaryAdverseDeltaPercent"] = pair.PrimaryDelta,
				["cpuAdverseDeltaPercent"] = pair.CpuDelta,
				["allocationAdverseDeltaPercent"] = pair.AllocationDelta,
				["rssAdverseDeltaPercent"] = pair.RssDelta,
				["rssAdverseDeltaBytes"] = pair.RssBytes
			}
		};
	}

	static JsonObject ArmNode(string pairId, ArmComputation arm, int sequence, bool worker)
	{
		var mode = arm.Enabled ? "telemetry_enabled" : "telemetry_disabled";
		var raw = new JsonObject
		{
			["cpuTimeStartMicroseconds"] = arm.CpuStart,
			["cpuTimeEndMicroseconds"] = arm.CpuEnd,
			["allocatedBytesStart"] = arm.AllocatedStart,
			["allocatedBytesEnd"] = arm.AllocatedEnd,
			["rssSamplesBytes"] = Longs(arm.Rss)
		};
		if (worker)
			raw["messages"] = Messages(arm);
		else
			raw["requests"] = Requests(arm);

		return new JsonObject
		{
			["armId"] = pairId + "." + mode,
			["mode"] = mode,
			["sequence"] = sequence,
			["durationMicroseconds"] = arm.DurationMicroseconds,
			["raw"] = raw,
			["measurements"] = new JsonObject
			{
				["successfulWorkCount"] = arm.Successful,
				["failedWorkCount"] = arm.Failed,
				["primaryMetricValue"] = arm.Primary,
				["hostCpuMicroseconds"] = arm.HostCpu,
				["hostAllocatedBytes"] = arm.HostAllocated,
				["steadyRssMedianBytes"] = arm.SteadyRss,
				["cpuMicrosecondsPerSuccessfulWork"] = arm.CpuPerWork,
				["allocatedBytesPerSuccessfulWork"] = arm.AllocPerWork
			}
		};
	}

	static JsonArray Requests(ArmComputation arm)
	{
		var array = new JsonArray();
		foreach (var request in arm.Requests)
		{
			array.Add(new JsonObject
			{
				["dispatchOrdinal"] = request.DispatchOrdinal,
				["cycleOrdinal"] = request.CycleOrdinal,
				["requestIdentitySha256"] = request.RequestIdentitySha256,
				["httpStatusCode"] = request.HttpStatusCode,
				["success"] = request.Success,
				["elapsedMicroseconds"] = request.ElapsedMicroseconds
			});
		}

		return array;
	}

	static JsonArray Messages(ArmComputation arm)
	{
		var array = new JsonArray();
		foreach (var message in arm.Messages)
		{
			array.Add(new JsonObject
			{
				["messageOrdinal"] = message.MessageOrdinal,
				["publisherIndex"] = message.PublisherIndex,
				["payloadIdentitySha256"] = message.PayloadIdentitySha256,
				["completionOffsetMicroseconds"] = message.CompletionOffsetMicroseconds,
				["acknowledged"] = message.Acknowledged
			});
		}

		return array;
	}

	static (JsonObject Node, bool Noisy) SpreadNode(string workload, PairComputation[] pairs)
	{
		var disabled = EvidenceMath.Spread(pairs.Select(pair => pair.Disabled!.Primary).ToArray());
		var enabled = EvidenceMath.Spread(pairs.Select(pair => pair.Enabled!.Primary).ToArray());
		var noisy = disabled.Coefficient > 5d || enabled.Coefficient > 5d;
		var node = new JsonObject
		{
			["disabled"] = Spread(disabled),
			["enabled"] = Spread(enabled),
			["noisy"] = noisy
		};
		_ = workload;
		return (node, noisy);
	}

	static JsonObject Spread((double Mean, double Deviation, double Coefficient) value) =>
		new()
		{
			["meanPrimaryMetricValue"] = value.Mean,
			["sampleStandardDeviation"] = value.Deviation,
			["coefficientOfVariationPercent"] = value.Coefficient
		};

	static List<DimensionRow> Dimensions(PairComputation[] r3, PairComputation[] r5)
	{
		var rows = new List<DimensionRow>(8);
		rows.Add(Dimension("r3_api_p95_latency", r3, "primary", 5d, false));
		rows.Add(Dimension("r5_worker_throughput", r5, "primary", 5d, false));
		rows.Add(Dimension("r3_cpu_per_work", r3, "cpu", 10d, false));
		rows.Add(Dimension("r5_cpu_per_work", r5, "cpu", 10d, false));
		rows.Add(Dimension("r3_allocation_per_work", r3, "alloc", 10d, false));
		rows.Add(Dimension("r5_allocation_per_work", r5, "alloc", 10d, false));
		rows.Add(Dimension("r3_steady_rss", r3, "rss", 10d, true));
		rows.Add(Dimension("r5_steady_rss", r5, "rss", 10d, true));
		return rows;
	}

	static DimensionRow Dimension(string name, PairComputation[] pairs, string metric, double band, bool rss)
	{
		var percents = pairs.Select(pair => metric switch
		{
			"cpu" => pair.CpuDelta,
			"alloc" => pair.AllocationDelta,
			"rss" => pair.RssDelta,
			_ => pair.PrimaryDelta
		}).ToArray();
		var percent = EvidenceMath.Median(percents);
		var bytes = rss ? EvidenceMath.Median(pairs.Select(pair => pair.RssBytes).ToArray()) : 0d;
		var adverse = percents.Count(value => value > 0d);
		var exceeded = rss ? percent > band && bytes > 67_108_864d : percent > band;
		return new DimensionRow(name, percent, bytes, adverse, exceeded, exceeded && adverse >= 2);
	}

	static JsonArray DimensionArray(List<DimensionRow> rows)
	{
		var array = new JsonArray();
		foreach (var row in rows)
		{
			array.Add(new JsonObject
			{
				["name"] = row.Name,
				["medianAdverseDeltaPercent"] = row.Percent,
				["medianAdverseDeltaBytes"] = row.Bytes,
				["adversePairCount"] = row.Adverse,
				["bandExceeded"] = row.Band,
				["candidateRegression"] = row.Candidate
			});
		}

		return array;
	}

	static JsonObject Trend(ExecutionDraft draft, JsonObject plan, string status, List<DimensionRow> dimensions)
	{
		if (!string.Equals(draft.EventName, "schedule", StringComparison.Ordinal))
			return EmptyTrend();

		var key = ComparabilityKey(draft, plan);
		var selected = SelectPriors(key, draft.Priors);
		var current = dimensions.Where(row => row.Candidate).Select(row => row.Name).ToHashSet(StringComparer.Ordinal);
		foreach (var prior in selected)
			current.IntersectWith(prior.CandidateDimensions);

		var triggered = status == "candidate-regression" &&
						selected.Count == 2 &&
						selected.All(prior => prior.Status == "candidate-regression") &&
						current.Count > 0;
		var names = triggered ? current.OrderBy(name => name, StringComparer.Ordinal).ToArray() : [];
		var refs = new JsonArray();
		foreach (var prior in selected)
		{
			refs.Add(new JsonObject
			{
				["artifactSha256"] = prior.Sha256,
				["runId"] = prior.RunId,
				["runAttempt"] = prior.RunAttempt,
				["artifactIdentity"] = prior.RunId.ToString(CultureInfo.InvariantCulture) + "." + prior.RunAttempt.ToString(CultureInfo.InvariantCulture),
				["comparabilityKeySha256"] = prior.Key
			});
		}

		return new JsonObject
		{
			["comparablePriorArtifacts"] = refs,
			["threeRunInvestigationTriggered"] = triggered,
			["triggeredDimensions"] = Strings(names)
		};
	}

	static JsonObject EmptyTrend() =>
		new()
		{
			["comparablePriorArtifacts"] = new JsonArray(),
			["threeRunInvestigationTriggered"] = false,
			["triggeredDimensions"] = new JsonArray()
		};

	static List<PriorRow> SelectPriors(string key, IReadOnlyList<string> artifacts)
	{
		var seen = new HashSet<string>(StringComparer.Ordinal);
		var rows = new List<PriorRow>();
		foreach (var json in artifacts)
		{
			var sha = CanonicalJson.Sha256(Encoding.UTF8.GetBytes(json));
			if (!seen.Add(sha) || !TryPrior(json, sha, out var row))
				continue;

			if (row.EventName == "schedule" && row.Key == key && row.Status is "target-met" or "candidate-regression" or "noisy")
				rows.Add(row);
		}

		return rows.OrderByDescending(row => row.GeneratedAt, StringComparer.Ordinal)
				   .ThenByDescending(row => row.RunId)
				   .ThenByDescending(row => row.RunAttempt)
				   .Take(2)
				   .OrderBy(row => row.GeneratedAt, StringComparer.Ordinal)
				   .ThenBy(row => row.RunId)
				   .ThenBy(row => row.RunAttempt)
				   .ToList();
	}

	static bool TryPrior(string json, string sha, out PriorRow row)
	{
		row = new PriorRow();
		try
		{
			using var document = JsonDocument.Parse(json);
			var root = document.RootElement;
			var result = root.GetProperty("result");
			var workflow = root.GetProperty("workflow");
			row.Status = result.GetProperty("status").GetString() ?? "";
			row.EventName = workflow.GetProperty("event").GetString() ?? "";
			row.GeneratedAt = root.GetProperty("generatedAtUtc").GetString() ?? "";
			row.RunId = workflow.GetProperty("runId").GetInt64();
			row.RunAttempt = workflow.GetProperty("runAttempt").GetInt32();
			row.Sha256 = sha;
			if (result.TryGetProperty("comparability", out var comparability))
				row.Key = comparability.GetProperty("keySha256").GetString() ?? "";

			if (result.TryGetProperty("dimensions", out var dimensions))
			{
				foreach (var dimension in dimensions.EnumerateArray())
				{
					if (dimension.GetProperty("candidateRegression").GetBoolean())
						row.CandidateDimensions.Add(dimension.GetProperty("name").GetString() ?? "");
				}
			}

			return true;
		}
		catch (Exception)
		{
			return false;
		}
	}

	static JsonObject OutageNode(string workload, string role, string hash, OutageComputation outage)
	{
		var source = outage.Source;
		return new JsonObject
		{
			["workloadId"] = workload,
			["workloadDefinitionSha256"] = hash,
			["hostRole"] = role,
			["faultMode"] = "receiver_unreachable",
			["healthyReferenceSeconds"] = HealthyReferenceSeconds,
			["outageSeconds"] = OutageSeconds,
			["rssSampleIntervalSeconds"] = 1,
			["rollingMedianWindowSeconds"] = 60,
			["healthyRssSamplesBytes"] = Longs(outage.Healthy),
			["outageRssSamplesBytes"] = Longs(outage.Outage),
			["outageRollingMedianBytes"] = Doubles(outage.Rolling),
			["healthyReferenceMedianBytes"] = outage.HealthyMedian,
			["maximumAdditionalOutageRssBytes"] = outage.MaximumAdditional,
			["additionalRssInvestigationValueBytes"] = 134_217_728,
			["additionalRssInvestigationExceeded"] = outage.AdditionalExceeded,
			["plateauOlsSlopeBytesPerMinute"] = outage.PlateauSlope,
			["plateauSlopeInvestigationValueBytesPerMinute"] = 524_288,
			["plateauSlopeInvestigationExceeded"] = outage.PlateauExceeded,
			["minute2RollingMedianBytes"] = outage.Minute2,
			["minute3RollingMedianBytes"] = outage.Minute3,
			["minute2To3IncreaseBytes"] = outage.MinuteIncrease,
			["minute2To3InvestigationValueBytes"] = 4_194_304,
			["minute2To3InvestigationExceeded"] = outage.MinuteExceeded,
			["businessSuccessfulWorkCount"] = source.BusinessSuccessfulWorkCount,
			["businessFailedBecauseOfTelemetryCount"] = source.BusinessFailedBecauseOfTelemetryCount,
			["receiverReceiptsBeforeOutage"] = Receipt(source.Before),
			["receiverReceiptsDuringOutage"] = Receipt(source.During),
			["exporterFailureOrDropDiagnosticCount"] = source.ExporterFailureOrDropDiagnosticCount,
			["receiverRecoveryOffsetMicroseconds"] = source.Recovery?.Logs ?? 0,
			["firstFreshReceiptAfterRecoveryMicroseconds"] = Receipt(source.FirstFresh ?? new ReceiptDraft(0, 0, 0)),
			["runtimeHostRestartCount"] = source.RuntimeHostRestartCount
		};
	}

	static JsonObject Receipt(ReceiptDraft receipt) =>
		new()
		{
			["logs"] = receipt.Logs,
			["traces"] = receipt.Traces,
			["metrics"] = receipt.Metrics
		};

	static JsonObject Invariants() =>
		new()
		{
			["sameCommitAndBinariesAcrossArms"] = true,
			["sameBusinessCodeAcrossArms"] = true,
			["sameWorkloadSequenceAcrossArms"] = true,
			["databaseAndHostResetPerArm"] = true,
			["businessResultsEqual"] = true,
			["persistenceStampsEqual"] = true,
			["customMetricRecordingEqual"] = true,
			["messageCompletionEqual"] = true,
			["enabledUsesAllSignalsAlwaysOnAndHealthyReceiver"] = true,
			["disabledUsesSameBinariesWithTelemetryDisabled"] = true,
			["outageBusinessResultsUnaffected"] = true,
			["outageRecoveredWithoutRuntimeHostRestart"] = true
		};

	static bool SubjectReady(ExecutionDraft draft) =>
		draft.CaptureSubject && Hex(draft.PackageSha256, 64) && Hex(draft.ApiBinarySha256, 64) && Hex(draft.WorkerBinarySha256, 64) && Hex(draft.CommitSha, 40);

	static bool EnvironmentReady(ExecutionDraft draft) =>
		draft.CaptureEnvironment &&
		draft.Architecture is "x64" or "arm64" &&
		draft.RunnerImage.Length > 0 &&
		draft.SqlServerImageDigest.StartsWith("sha256:", StringComparison.Ordinal) &&
		Hex(draft.SqlServerImageDigest["sha256:".Length..], 64);

	static JsonObject Subject(ExecutionDraft draft) =>
		new()
		{
			["templatePackageFileName"] = draft.PackageFileName,
			["templatePackageSha256"] = draft.PackageSha256,
			["binaries"] = new JsonArray(
				new JsonObject { ["role"] = "api", ["relativePath"] = "R3.Api/R3.Api.dll", ["sha256"] = draft.ApiBinarySha256 },
				new JsonObject { ["role"] = "worker", ["relativePath"] = "R5.Worker/R5.Worker.dll", ["sha256"] = draft.WorkerBinarySha256 })
		};

	static JsonObject Environment(ExecutionDraft draft) =>
		new()
		{
			["runnerImage"] = draft.RunnerImage,
			["osDescription"] = draft.OsDescription,
			["kernelVersion"] = draft.KernelVersion,
			["architecture"] = draft.Architecture,
			["cpuModel"] = draft.CpuModel,
			["logicalProcessorCount"] = draft.LogicalProcessorCount,
			["totalMemoryBytes"] = draft.TotalMemoryBytes,
			["dotnetSdkVersion"] = draft.DotnetSdkVersion,
			["dotnetRuntimeVersion"] = draft.DotnetRuntimeVersion,
			["otelPackageTrain"] = "1.17.0",
			["rabbitMqVersion"] = draft.RabbitMqVersion,
			["sqlServerImage"] = SqlServerImage,
			["sqlServerImageDigest"] = draft.SqlServerImageDigest,
			["receiverVersion"] = draft.ReceiverVersion,
			["timeZone"] = "UTC"
		};

	static JsonObject Comparability(ExecutionDraft draft, JsonObject plan)
	{
		var environment = Environment(draft);
		var components = Components(draft, plan, environment);
		return new JsonObject
		{
			["environmentFingerprintSha256"] = CanonicalJson.Sha256(environment),
			["components"] = components,
			["keySha256"] = CanonicalJson.Sha256(components)
		};
	}

	static string ComparabilityKey(ExecutionDraft draft, JsonObject plan)
	{
		var environment = Environment(draft);
		return CanonicalJson.Sha256(Components(draft, plan, environment));
	}

	static JsonObject Components(ExecutionDraft draft, JsonObject plan, JsonObject environment)
	{
		var r3 = plan["r3"]!;
		var r5 = plan["r5"]!;
		return new JsonObject
		{
			["schemaVersion"] = SchemaVersion,
			["runnerImage"] = environment["runnerImage"]!.GetValue<string>(),
			["architecture"] = environment["architecture"]!.GetValue<string>(),
			["dotnetSdkVersion"] = environment["dotnetSdkVersion"]!.GetValue<string>(),
			["dotnetRuntimeVersion"] = environment["dotnetRuntimeVersion"]!.GetValue<string>(),
			["otelPackageTrain"] = environment["otelPackageTrain"]!.GetValue<string>(),
			["rabbitMqVersion"] = environment["rabbitMqVersion"]!.GetValue<string>(),
			["sqlServerImageDigest"] = environment["sqlServerImageDigest"]!.GetValue<string>(),
			["receiverVersion"] = environment["receiverVersion"]!.GetValue<string>(),
			["generatorVersion"] = plan["generatorVersion"]!.GetValue<string>(),
			["r3WorkloadDefinitionSha256"] = r3["workloadDefinitionSha256"]!.GetValue<string>(),
			["r3SeedFixtureSha256"] = r3["seedFixtureSha256"]!.GetValue<string>(),
			["r3PayloadSetSha256"] = r3["payloadSetSha256"]!.GetValue<string>(),
			["r3RequestCycleSha256"] = r3["requestCycleSha256"]!.GetValue<string>(),
			["r5WorkloadDefinitionSha256"] = r5["workloadDefinitionSha256"]!.GetValue<string>(),
			["r5PayloadSetSha256"] = r5["payloadSetSha256"]!.GetValue<string>(),
			["r5PublisherCount"] = 8,
			["r5PacingAlgorithm"] = r5["pacingAlgorithm"]!.GetValue<string>()
		};
	}

	static bool Hex(string value, int length) =>
		value.Length == length && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

	static JsonArray Strings(IEnumerable<string> values)
	{
		var array = new JsonArray();
		foreach (var value in values)
			array.Add(value);

		return array;
	}

	static JsonArray Longs(IEnumerable<long> values)
	{
		var array = new JsonArray();
		foreach (var value in values)
			array.Add(value);

		return array;
	}

	static JsonArray Doubles(IEnumerable<double> values)
	{
		var array = new JsonArray();
		foreach (var value in values)
			array.Add(value);

		return array;
	}

	static string ReadSqlServerImage()
	{
		var path = FindSqlServerImageLock();
		try
		{
			using var document = JsonDocument.Parse(File.ReadAllText(path));
			var repository = SqlLockString(document.RootElement, path, "repository");
			var provenanceTag = SqlLockString(document.RootElement, path, "provenanceTag");
			return repository + ":" + provenanceTag;
		}
		catch (JsonException exception)
		{
			throw new InvalidOperationException($"SQL Server image lock '{path}' is not valid JSON.", exception);
		}
	}

	static string SqlLockString(JsonElement root, string path, string name)
	{
		if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
			throw new InvalidOperationException($"SQL Server image lock '{path}' must contain string property '{name}'.");

		var value = property.GetString();
		if (string.IsNullOrWhiteSpace(value))
			throw new InvalidOperationException($"SQL Server image lock '{path}' property '{name}' is empty.");

		return value;
	}

	static string FindSqlServerImageLock()
	{
		var relative = Path.Combine("eng", "mssql-server-image.lock.json");
		foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
		{
			if (string.IsNullOrWhiteSpace(start))
				continue;

			for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
			{
				var candidate = Path.Combine(directory.FullName, relative);
				if (File.Exists(candidate))
					return candidate;
			}
		}

		throw new FileNotFoundException("Could not find eng/mssql-server-image.lock.json by walking parent directories from the application base directory and the current directory.", relative);
	}

	sealed class DimensionRow
	{
		public DimensionRow(string name, double percent, double bytes, int adverse, bool band, bool candidate)
		{
			Name = name;
			Percent = percent;
			Bytes = bytes;
			Adverse = adverse;
			Band = band;
			Candidate = candidate;
		}

		public string Name { get; }
		public double Percent { get; }
		public double Bytes { get; }
		public int Adverse { get; }
		public bool Band { get; }
		public bool Candidate { get; }
	}

	sealed class PriorRow
	{
		public string Status { get; set; } = "";
		public string EventName { get; set; } = "";
		public string GeneratedAt { get; set; } = "";
		public long RunId { get; set; }
		public int RunAttempt { get; set; }
		public string Sha256 { get; set; } = "";
		public string Key { get; set; } = "";
		public HashSet<string> CandidateDimensions { get; } = new(StringComparer.Ordinal);
	}
}
