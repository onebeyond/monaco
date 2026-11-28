using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Monaco.Eng.Characterization;

public static partial class CharacterizationEngine
{
	static readonly HashSet<string> InvalidCodes = new(StringComparer.Ordinal)
	{
		"binary_or_commit_drift",
		"business_invariant_failed",
		"evidence_structure_invalid",
		"measurement_missing_or_nonfinite",
		"outage_measurement_incomplete",
		"pair_count_or_order_invalid",
		"workload_definition_drift",
		"zero_denominator"
	};

	static readonly HashSet<string> CompleteCodes = new(StringComparer.Ordinal)
	{
		"allocation_band_exceeded",
		"cpu_band_exceeded",
		"primary_metric_band_exceeded",
		"rss_band_exceeded",
		"variability_over_5_percent"
	};

	static readonly string[] Phases = ["setup", "r3", "r5", "outage", "derivation", "validation"];

	public static IReadOnlyList<string> Validate(string? json) =>
		Validate(json, draft: null);

	public static IReadOnlyList<string> Validate(string? json, ExecutionDraft? draft)
	{
		var errors = new List<string>();
		try
		{
			if (string.IsNullOrWhiteSpace(json))
			{
				errors.Add("The authoritative file is missing.");
				return errors;
			}

			var scanned = Scan(json);
			if (scanned is not null)
			{
				errors.Add(scanned);
				return errors;
			}

			using var document = JsonDocument.Parse(json);
			ValidateDocument(document.RootElement, errors);
			if (errors.Count == 0 && draft is not null)
				CompareAssignment(document.RootElement, draft, errors);
		}
		catch (Exception exception)
		{
			errors.Add(exception.Message);
		}

		return errors;
	}

	public static string Summarize(string json)
	{
		var errors = Validate(json);
		if (errors.Count > 0)
			throw new InvalidOperationException(string.Join(" ", errors));

		using var document = JsonDocument.Parse(json);
		var root = document.RootElement;
		var workflow = root.GetProperty("workflow");
		var result = root.GetProperty("result");
		var plan = root.GetProperty("runPlan");
		var builder = new StringBuilder();
		builder.AppendLine(AdvisorySentence);
		builder.Append("Artifact: ").AppendLine(ArtifactName);
		builder.Append("Run: ").Append(workflow.GetProperty("runId").GetInt64().ToString(CultureInfo.InvariantCulture)).Append('.').Append(workflow.GetProperty("runAttempt").GetInt32().ToString(CultureInfo.InvariantCulture)).AppendLine();
		builder.Append("Commit: ").AppendLine(workflow.GetProperty("commitSha").GetString());
		builder.Append("Status: ").AppendLine(result.GetProperty("status").GetString());
		builder.Append("Reasons: ").AppendLine(string.Join(", ", result.GetProperty("reasonCodes").EnumerateArray().Select(code => code.GetString())));
		builder.Append("R3 workload: ").AppendLine(plan.GetProperty("r3").GetProperty("workloadDefinitionSha256").GetString());
		builder.Append("R5 workload: ").AppendLine(plan.GetProperty("r5").GetProperty("workloadDefinitionSha256").GetString());
		if (result.TryGetProperty("comparability", out var comparability))
		{
			builder.Append("Comparability: ").AppendLine(comparability.GetProperty("keySha256").GetString());
			var subject = result.GetProperty("subject");
			builder.Append("Package: ").AppendLine(subject.GetProperty("templatePackageSha256").GetString());
			var variability = result.GetProperty("workloads").EnumerateArray().Select(workload => workload.GetProperty("workloadId").GetString() + " noisy=" + workload.GetProperty("variability").GetProperty("noisy").GetBoolean());
			builder.Append("Variability: ").AppendLine(string.Join(", ", variability));
			foreach (var dimension in result.GetProperty("dimensions").EnumerateArray())
				builder.Append(dimension.GetProperty("name").GetString()).Append(" median=").Append(dimension.GetProperty("medianAdverseDeltaPercent").GetDouble().ToString(CultureInfo.InvariantCulture)).Append(" candidate=").Append(dimension.GetProperty("candidateRegression").GetBoolean()).AppendLine();

			foreach (var outage in result.GetProperty("outageObservations").EnumerateArray())
				builder.Append(outage.GetProperty("workloadId").GetString()).Append(" additional=").Append(outage.GetProperty("additionalRssInvestigationExceeded").GetBoolean()).Append(" plateau=").Append(outage.GetProperty("plateauSlopeInvestigationExceeded").GetBoolean()).Append(" minute=").Append(outage.GetProperty("minute2To3InvestigationExceeded").GetBoolean()).Append(" recoveryUs=").Append(outage.GetProperty("receiverRecoveryOffsetMicroseconds").GetInt64().ToString(CultureInfo.InvariantCulture)).AppendLine();

			var trend = result.GetProperty("trend");
			builder.Append("Three-run: ").Append(trend.GetProperty("threeRunInvestigationTriggered").GetBoolean()).Append(' ').AppendLine(string.Join(", ", trend.GetProperty("triggeredDimensions").EnumerateArray().Select(item => item.GetString())));
		}

		return builder.ToString();
	}

	static void CompareAssignment(JsonElement root, ExecutionDraft draft, List<string> errors)
	{
		using var expectedDocument = JsonDocument.Parse(Classify(draft));
		var expected = expectedDocument.RootElement.GetProperty("result");
		var actual = root.GetProperty("result");
		if (actual.GetProperty("status").GetString() != expected.GetProperty("status").GetString())
			errors.Add("Status does not match the execution record.");

		if (Codes(actual) != Codes(expected))
			errors.Add("Reason codes do not match the execution record.");

		if (actual.TryGetProperty("failurePhase", out var phase) && phase.GetString() != expected.GetProperty("failurePhase").GetString())
			errors.Add("Failure phase does not match the execution record.");

		if (actual.TryGetProperty("availableEvidence", out var evidence))
		{
			var expectedEvidence = expected.GetProperty("availableEvidence");
			if (Codes(evidence.GetProperty("completedPairIds")) != Codes(expectedEvidence.GetProperty("completedPairIds")))
				errors.Add("Completed pair ids do not match the execution record.");
		}
	}

	static string Codes(JsonElement parent)
	{
		var element = parent.ValueKind == JsonValueKind.Array ? parent : parent.GetProperty("reasonCodes");
		return string.Join("|", element.EnumerateArray().Select(item => item.GetString()));
	}

	static void ValidateDocument(JsonElement root, List<string> errors)
	{
		if (!HasExactly(root, "schemaVersion", "generatedAtUtc", "workflow", "runPlan", "result"))
			errors.Add("The envelope members are not the closed set.");

		if (root.TryGetProperty("schemaVersion", out var version) && version.GetString() != SchemaVersion)
			errors.Add("schemaVersion is not the characterization contract.");

		if (!root.TryGetProperty("workflow", out var workflow) || !root.TryGetProperty("runPlan", out var plan) || !root.TryGetProperty("result", out var result))
			return;

		ValidateWorkflow(workflow, errors);
		var literals = ValidatePlan(plan, errors);
		if (!result.TryGetProperty("status", out var statusElement) || statusElement.ValueKind != JsonValueKind.String)
		{
			errors.Add("Result status is missing.");
			return;
		}

		var status = statusElement.GetString();
		var codes = ReadCodes(result, errors);
		if (status == "invalid")
			ValidateInvalid(result, codes, literals, errors);
		else if (status is "target-met" or "candidate-regression" or "noisy")
			ValidateComplete(result, plan, workflow, status, codes, literals, errors);
		else
			errors.Add("Result status is not a known branch.");
	}

	static void ValidateWorkflow(JsonElement workflow, List<string> errors)
	{
		if (!HasExactly(workflow, "repository", "workflowFile", "runId", "runAttempt", "artifactIdentity", "event", "ref", "commitSha"))
			errors.Add("Workflow members are not the closed set.");

		if (workflow.TryGetProperty("repository", out var repository) && repository.GetString() != Repository)
			errors.Add("Repository is not onebeyond/monaco.");

		if (workflow.TryGetProperty("workflowFile", out var file) && file.GetString() != WorkflowFile)
			errors.Add("Workflow file is not the characterization workflow.");

		if (!workflow.TryGetProperty("event", out var eventName) || eventName.GetString() is not ("schedule" or "workflow_dispatch"))
			errors.Add("Workflow event is not schedule or workflow_dispatch.");

		if (workflow.TryGetProperty("runId", out var runId) && workflow.TryGetProperty("runAttempt", out var attempt) && workflow.TryGetProperty("artifactIdentity", out var identity))
		{
			var expected = runId.GetInt64().ToString(CultureInfo.InvariantCulture) + "." + attempt.GetInt32().ToString(CultureInfo.InvariantCulture);
			if (identity.GetString() != expected)
				errors.Add("Artifact identity is not run id plus attempt.");
		}
	}

	static bool ValidatePlan(JsonElement plan, List<string> errors)
	{
		if (!plan.TryGetProperty("r3", out var r3) || !plan.TryGetProperty("r5", out var r5))
		{
			errors.Add("Run plan is missing a workload.");
			return false;
		}

		var literals = LiteralsHold(r3, r5);
		if (!HashMatches(r3, errors) || !HashMatches(r5, errors))
			return literals;

		if (r3.TryGetProperty("requestCycle", out var cycle) && r3.TryGetProperty("payloadSetSha256", out var payloadHash) && r3.TryGetProperty("requestCycleSha256", out var cycleHash))
		{
			var payloads = new JsonArray();
			foreach (var entry in cycle.EnumerateArray())
				payloads.Add(entry.GetProperty("payloadSha256").GetString());

			if (CanonicalJson.Sha256(payloads) != payloadHash.GetString())
				errors.Add("R3 payload set hash does not match the cycle.");

			if (CanonicalJson.Sha256(Encoding.UTF8.GetBytes(CanonicalJson.Of(cycle))) != cycleHash.GetString())
				errors.Add("R3 request cycle hash does not match the cycle.");
		}

		return literals;
	}

	static bool HashMatches(JsonElement workload, List<string> errors)
	{
		var node = JsonNode.Parse(workload.GetRawText())!.AsObject();
		var stated = node["workloadDefinitionSha256"]?.GetValue<string>();
		node.Remove("workloadDefinitionSha256");
		if (stated is null || CanonicalJson.Sha256(node) != stated)
		{
			errors.Add("Workload definition hash does not match its fields.");
			return false;
		}

		return true;
	}

	static bool LiteralsHold(JsonElement r3, JsonElement r5)
	{
		if (Text(r3, "workloadId") != "R3" || Text(r3, "definitionVersion") != "r3/v2" || Text(r3, "deterministicSeed") != WorkloadCatalog.R3Seed)
			return false;

		if (Integer(r3, "warmupSeconds") != R3WarmupSeconds || Integer(r3, "measurementSeconds") != MeasurementSeconds || Integer(r3, "seededCompanies") != 256 || Integer(r3, "concurrency") != 32)
			return false;

		if (Text(r5, "workloadId") != "R5" || Text(r5, "definitionVersion") != "r5/v2" || Text(r5, "contract") != "ProductCreated" || Text(r5, "deterministicSeed") != WorkloadCatalog.R5Seed)
			return false;

		if (Integer(r5, "warmupMessages") != R5WarmupMessages || Integer(r5, "measurementBacklogMessages") != R5BacklogMessages || Integer(r5, "measurementSeconds") != MeasurementSeconds || Integer(r5, "publisherCount") != 8)
			return false;

		if (!r3.TryGetProperty("requestCycle", out var cycle))
			return false;

		var index = 0;
		foreach (var entry in cycle.EnumerateArray())
		{
			if (entry.GetProperty("operation").GetString() != WorkloadCatalog.Operations[index])
				return false;

			index++;
		}

		return index == 10;
	}

	static void ValidateInvalid(JsonElement result, IReadOnlyList<string> codes, bool literals, List<string> errors)
	{
		if (!HasExactly(result, "status", "reasonCodes", "failurePhase", "completedAtUtc", "availableEvidence"))
			errors.Add("Invalid result members are not the closed set.");

		if (codes.Any(code => !InvalidCodes.Contains(code)) || codes.Count != codes.Distinct(StringComparer.Ordinal).Count() || !codes.SequenceEqual(codes.OrderBy(code => code, StringComparer.Ordinal)))
			errors.Add("Invalid reason codes are not the sorted applicable set.");

		if (!literals && !codes.Contains("workload_definition_drift"))
			errors.Add("A drifted workload literal is missing workload_definition_drift.");

		if (!result.TryGetProperty("failurePhase", out var phase) || phase.ValueKind != JsonValueKind.String || !Phases.Contains(phase.GetString()))
			errors.Add("Failure phase is not a known phase.");

		if (!result.TryGetProperty("availableEvidence", out var evidence))
			return;

		if (!HasExactly(evidence, "subjectSnapshots", "environmentSnapshots", "completedPairIds", "completedWorkloadIds", "completedOutageWorkloadIds"))
			errors.Add("Available evidence members are not the closed set.");
	}

	static void ValidateComplete(JsonElement result, JsonElement plan, JsonElement workflow, string status, IReadOnlyList<string> codes, bool literals, List<string> errors)
	{
		if (!literals)
			errors.Add("A complete result uses a drifted workload literal.");

		if (codes.Any(code => !CompleteCodes.Contains(code)) || !codes.SequenceEqual(codes.OrderBy(code => code, StringComparer.Ordinal)))
			errors.Add("Complete reason codes are not the sorted applicable set.");

		if (!result.TryGetProperty("workloads", out var workloads))
		{
			errors.Add("Complete result is missing workloads.");
			return;
		}

		var catalog = WorkloadCatalog.R3Plan(drift: false);
		var cycle = plan.GetProperty("r3").GetProperty("requestCycle");
		var ordinal = 0;
		foreach (var entry in cycle.EnumerateArray())
		{
			if (entry.GetProperty("requestIdentitySha256").GetString() != WorkloadCatalog.RequestIdentity(ordinal) || entry.GetProperty("payloadSha256").GetString() != CanonicalJson.Sha256(WorkloadCatalog.Body(ordinal)))
				errors.Add("Request cycle does not match the checked-in workload.");

			ordinal++;
		}

		if (plan.GetProperty("r3").GetProperty("seedFixtureSha256").GetString() != catalog["seedFixtureSha256"]!.GetValue<string>())
			errors.Add("Seed fixture hash does not match the checked-in workload.");

		var pairs = new List<PairComputation>();
		var worker = false;
		foreach (var workload in workloads.EnumerateArray())
		{
			foreach (var pairElement in workload.GetProperty("pairs").EnumerateArray())
			{
				var arms = pairElement.GetProperty("arms").EnumerateArray().ToArray();
				if (arms.Length != 2)
				{
					errors.Add("A pair does not contain two arms.");
					return;
				}

				var first = ReadArm(arms[0], worker);
				var second = ReadArm(arms[1], worker);
				var pair = new PairComputation
				{
					Index = pairElement.GetProperty("pairIndex").GetInt32(),
					First = first,
					Second = second,
					Disabled = first.Enabled ? second : first,
					Enabled = first.Enabled ? first : second,
					OrderValid = true
				};
				EvidenceMath.ApplyDeltas(pair, worker);
				CompareNumber(pairElement.GetProperty("deltas").GetProperty("primaryAdverseDeltaPercent").GetDouble(), pair.PrimaryDelta, errors, "primary delta");
				CompareNumber(arms[0].GetProperty("measurements").GetProperty("primaryMetricValue").GetDouble(), first.Primary, errors, "primary metric");
				CompareNumber(arms[0].GetProperty("measurements").GetProperty("steadyRssMedianBytes").GetDouble(), first.SteadyRss, errors, "steady RSS");
				pairs.Add(pair);
			}

			worker = true;
		}

		if (pairs.Count != 6)
		{
			errors.Add("Complete result does not contain six pairs.");
			return;
		}

		var rows = Dimensions(pairs.Take(3).ToArray(), pairs.Skip(3).ToArray());
		var noisy = EvidenceMath.Spread(pairs.Take(3).Select(pair => pair.Disabled!.Primary).ToArray()).Coefficient > 5d ||
					EvidenceMath.Spread(pairs.Take(3).Select(pair => pair.Enabled!.Primary).ToArray()).Coefficient > 5d ||
					EvidenceMath.Spread(pairs.Skip(3).Select(pair => pair.Disabled!.Primary).ToArray()).Coefficient > 5d ||
					EvidenceMath.Spread(pairs.Skip(3).Select(pair => pair.Enabled!.Primary).ToArray()).Coefficient > 5d;
		var candidate = rows.Any(row => row.Candidate);
		var expectedStatus = noisy ? "noisy" : candidate ? "candidate-regression" : "target-met";
		if (status != expectedStatus)
			errors.Add("Status does not match the recomputed measurements.");

		if (result.TryGetProperty("dimensions", out var dimensions))
		{
			var index = 0;
			foreach (var dimension in dimensions.EnumerateArray())
			{
				if (index >= rows.Count || dimension.GetProperty("candidateRegression").GetBoolean() != rows[index].Candidate)
					errors.Add("A dimension does not match the recomputed band.");

				CompareNumber(dimension.GetProperty("medianAdverseDeltaPercent").GetDouble(), rows[index].Percent, errors, "dimension median");
				index++;
			}
		}

		if (workflow.TryGetProperty("event", out var eventName) &&
			eventName.GetString() == "workflow_dispatch" &&
			result.TryGetProperty("trend", out var trend) &&
			(trend.GetProperty("threeRunInvestigationTriggered").GetBoolean() ||
			 trend.GetProperty("comparablePriorArtifacts").GetArrayLength() != 0 ||
			 trend.GetProperty("triggeredDimensions").GetArrayLength() != 0))
			errors.Add("A manual dispatch published a trend.");
	}

	static ArmComputation ReadArm(JsonElement arm, bool worker)
	{
		var raw = arm.GetProperty("raw");
		var computation = new ArmComputation
		{
			Enabled = arm.GetProperty("mode").GetString() == "telemetry_enabled",
			DurationMicroseconds = arm.GetProperty("durationMicroseconds").GetInt64(),
			CpuStart = raw.GetProperty("cpuTimeStartMicroseconds").GetInt64(),
			CpuEnd = raw.GetProperty("cpuTimeEndMicroseconds").GetInt64(),
			AllocatedStart = raw.GetProperty("allocatedBytesStart").GetInt64(),
			AllocatedEnd = raw.GetProperty("allocatedBytesEnd").GetInt64(),
			Rss = raw.GetProperty("rssSamplesBytes").EnumerateArray().Select(item => item.GetInt64()).ToArray()
		};
		if (worker)
		{
			computation.Messages = raw.GetProperty("messages").EnumerateArray().Select(message => new MessageComputation
			{
				MessageOrdinal = message.GetProperty("messageOrdinal").GetInt32(),
				PublisherIndex = message.GetProperty("publisherIndex").GetInt32(),
				PayloadIdentitySha256 = message.GetProperty("payloadIdentitySha256").GetString() ?? "",
				CompletionOffsetMicroseconds = message.GetProperty("completionOffsetMicroseconds").GetInt64(),
				Acknowledged = message.GetProperty("acknowledged").GetBoolean()
			}).ToArray();
		}
		else
		{
			computation.Requests = raw.GetProperty("requests").EnumerateArray().Select(request => new RequestComputation
			{
				DispatchOrdinal = request.GetProperty("dispatchOrdinal").GetInt32(),
				CycleOrdinal = request.GetProperty("cycleOrdinal").GetInt32(),
				RequestIdentitySha256 = request.GetProperty("requestIdentitySha256").GetString() ?? "",
				HttpStatusCode = request.GetProperty("httpStatusCode").GetInt32(),
				Success = request.GetProperty("success").GetBoolean(),
				ElapsedMicroseconds = request.GetProperty("elapsedMicroseconds").GetInt64()
			}).ToArray();
		}

		EvidenceMath.Derive(computation, worker);
		return computation;
	}

	static IReadOnlyList<string> ReadCodes(JsonElement result, List<string> errors)
	{
		if (!result.TryGetProperty("reasonCodes", out var codes) || codes.ValueKind != JsonValueKind.Array)
		{
			errors.Add("Reason codes are missing.");
			return [];
		}

		var values = new List<string>();
		foreach (var code in codes.EnumerateArray())
		{
			if (code.ValueKind != JsonValueKind.String)
			{
				errors.Add("A reason code is not a string.");
				return values;
			}

			values.Add(code.GetString() ?? "");
		}

		return values;
	}

	static void CompareNumber(double actual, double expected, List<string> errors, string name)
	{
		if (double.IsNaN(expected) || Math.Abs(actual - expected) > 0.000001d)
			errors.Add(name + " does not recompute.");
	}

	static bool HasExactly(JsonElement element, params string[] names)
	{
		if (element.ValueKind != JsonValueKind.Object)
			return false;

		var actual = element.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
		return actual.SetEquals(names);
	}

	static string? Text(JsonElement element, string name) =>
		element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	static int Integer(JsonElement element, string name) =>
		element.TryGetProperty(name, out var value) && value.TryGetInt32(out var integer) ? integer : int.MinValue;

	static string? Scan(string json)
	{
		if (json[0] == '\uFEFF')
			return "A byte-order mark is not allowed.";

		var bytes = Encoding.UTF8.GetBytes(json);
		var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
		var sets = new Stack<HashSet<string>>();
		try
		{
			while (reader.Read())
			{
				if (reader.TokenType == JsonTokenType.StartObject)
					sets.Push(new HashSet<string>(StringComparer.Ordinal));
				else if (reader.TokenType == JsonTokenType.EndObject)
					sets.Pop();
				else if (reader.TokenType == JsonTokenType.PropertyName && !sets.Peek().Add(reader.GetString()!))
					return "A JSON object repeats a member.";
			}
		}
		catch (JsonException exception)
		{
			return exception.Message;
		}

		return reader.BytesConsumed == bytes.Length ? null : "Trailing data is not allowed.";
	}
}
