using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Monaco.Eng.Characterization;

static class WorkloadCatalog
{
	public const string R3Seed = "monaco-r3-v1";
	public const string R5Seed = "monaco-r5-v1";

	public static readonly string[] Operations =
	[
		"paginated_get",
		"paginated_get",
		"get_by_id",
		"paginated_get",
		"put",
		"paginated_get",
		"get_by_id",
		"paginated_get",
		"post",
		"paginated_get"
	];

	static readonly Lazy<JsonObject> CachedPlan = new(() => BuildPlan(drift: false));

	public static JsonObject RunPlan(bool drift) =>
		drift ? BuildPlan(true) : (JsonObject)CachedPlan.Value.DeepClone();

	static JsonObject BuildPlan(bool drift)
	{
		var r3 = R3Plan(drift);
		var r5 = R5Plan();
		return new JsonObject
		{
			["generatorVersion"] = "monaco-characterization-generator/v1",
			["r3"] = r3,
			["r5"] = r5
		};
	}

	public static JsonObject R3Plan(bool drift)
	{
		var cycle = RequestCycle();
		var payloadHashes = new JsonArray();
		foreach (var entry in cycle)
			payloadHashes.Add(entry["payloadSha256"]?.GetValue<string>() ?? "");

		var plan = new JsonObject
		{
			["workloadId"] = "R3",
			["definitionVersion"] = "r3/v2",
			["deterministicSeed"] = drift ? "monaco-r3-drift" : R3Seed,
			["seedExpansionAlgorithm"] = "sha256-counter-v1",
			["seededCompanies"] = 256,
			["concurrency"] = 32,
			["warmupSeconds"] = CharacterizationEngine.R3WarmupSeconds,
			["measurementSeconds"] = CharacterizationEngine.MeasurementSeconds,
			["resetDatabaseAndHostPerArm"] = true,
			["requestCycle"] = cycle,
			["seedFixtureSha256"] = SeedFixtureSha256(),
			["payloadSetSha256"] = CanonicalJson.Sha256(payloadHashes),
			["requestCycleSha256"] = CanonicalJson.Sha256(cycle)
		};
		plan["workloadDefinitionSha256"] = HashWithout(plan, "workloadDefinitionSha256");
		return plan;
	}

	public static JsonObject R5Plan()
	{
		var plan = new JsonObject
		{
			["workloadId"] = "R5",
			["definitionVersion"] = "r5/v2",
			["deterministicSeed"] = R5Seed,
			["seedExpansionAlgorithm"] = "sha256-counter-v1",
			["contract"] = "ProductCreated",
			["warmupMessages"] = CharacterizationEngine.R5WarmupMessages,
			["measurementBacklogMessages"] = CharacterizationEngine.R5BacklogMessages,
			["measurementSeconds"] = CharacterizationEngine.MeasurementSeconds,
			["publisherCount"] = 8,
			["maximumInFlightPerPublisher"] = 1,
			["pacingAlgorithm"] = "completion-permit-round-robin/v1",
			["completionAuthority"] = "rabbitmq_ack_plus_ready_unacked",
			["payloadSetSha256"] = R5PayloadSetSha256()
		};
		plan["workloadDefinitionSha256"] = HashWithout(plan, "workloadDefinitionSha256");
		return plan;
	}

	public static string Method(int cycleOrdinal) =>
		Operations[cycleOrdinal] switch
		{
			"put" => "PUT",
			"post" => "POST",
			_ => "GET"
		};

	public static string Path(int cycleOrdinal)
	{
		var operation = Operations[cycleOrdinal];
		if (operation is "paginated_get" or "post")
			return "/api/v1/Companies";

		var company = SelectCompany(cycleOrdinal);
		return "/api/v1/Companies/" + CompanyId(company).ToString("D");
	}

	public static string Query(int cycleOrdinal) =>
		Operations[cycleOrdinal] == "paginated_get" ? "Offset=0&Limit=20" : "";

	public static string ContentType(int cycleOrdinal) =>
		Operations[cycleOrdinal] is "put" or "post" ? "application/json" : "";

	public static byte[] Body(int cycleOrdinal)
	{
		var operation = Operations[cycleOrdinal];
		if (operation is not ("put" or "post"))
			return [];

		var digest = CanonicalJson.Digest(R3Seed, cycleOrdinal);
		var prefix = operation == "post" ? "post-" : "put-";
		var name = prefix + Hex(digest);
		var email = name + "@example.com";
		var json = "{\"city\":null,\"countryId\":null,\"county\":null,\"email\":\"" + email + "\",\"name\":\"" + name + "\",\"postCode\":null,\"street\":null,\"webSiteUrl\":null}";
		return Encoding.UTF8.GetBytes(json);
	}

	public static string RequestIdentity(int cycleOrdinal)
	{
		var identity = new JsonObject
		{
			["bodySha256"] = CanonicalJson.Sha256(Body(cycleOrdinal)),
			["contentType"] = ContentType(cycleOrdinal),
			["method"] = Method(cycleOrdinal),
			["path"] = Path(cycleOrdinal),
			["query"] = Query(cycleOrdinal)
		};
		return CanonicalJson.Sha256(identity);
	}

	public static byte[] MessageBody(int ordinal)
	{
		var digest = CanonicalJson.Digest(R5Seed, ordinal);
		var id = new Guid(digest.AsSpan(0, 16), bigEndian: true);
		var company = new Guid(digest.AsSpan(16, 16), bigEndian: true);
		var title = "p" + Convert.ToHexString(digest.AsSpan(0, 8)).ToLowerInvariant();
		var envelope = new JsonObject
		{
			["conversationId"] = company.ToString("D"),
			["headers"] = new JsonObject { ["Content-Type"] = "application/vnd.masstransit+json" },
			["message"] = new JsonObject
			{
				["companyId"] = company.ToString("D"),
				["description"] = title,
				["id"] = id.ToString("D"),
				["price"] = 1,
				["title"] = title
			},
			["messageId"] = id.ToString("D"),
			["messageType"] = new JsonArray("urn:message:R5.Messages.V1:ProductCreated"),
			["sentTime"] = "2026-01-01T00:00:00.000Z"
		};
		return Encoding.UTF8.GetBytes(CanonicalJson.Of(envelope));
	}

	public static string PayloadIdentity(int ordinal)
	{
		var identity = new JsonObject
		{
			["contentType"] = "application/vnd.masstransit+json",
			["contract"] = "ProductCreated",
			["headers"] = new JsonObject { ["Content-Type"] = "application/vnd.masstransit+json" },
			["payloadSha256"] = CanonicalJson.Sha256(MessageBody(ordinal))
		};
		return CanonicalJson.Sha256(identity);
	}

	public static Guid CompanyId(int index)
	{
		var digest = CanonicalJson.Digest(R3Seed, index);
		return new Guid(digest.AsSpan(0, 16), bigEndian: true);
	}

	public static string CompanyName(int index) =>
		"seed-" + Hex(CanonicalJson.Digest(R3Seed, index));

	public static string CompanyEmail(int index) =>
		Hex(CanonicalJson.Digest(R3Seed, index))[..16] + "@example.com";

	static JsonArray RequestCycle()
	{
		var cycle = new JsonArray();
		for (var ordinal = 0; ordinal < Operations.Length; ordinal++)
		{
			cycle.Add(new JsonObject
			{
				["cycleOrdinal"] = ordinal,
				["operation"] = Operations[ordinal],
				["payloadSha256"] = CanonicalJson.Sha256(Body(ordinal)),
				["requestIdentitySha256"] = RequestIdentity(ordinal)
			});
		}

		return cycle;
	}

	static string SeedFixtureSha256()
	{
		var companies = new JsonArray();
		for (var index = 0; index < 256; index++)
		{
			companies.Add(new JsonObject
			{
				["email"] = CompanyEmail(index),
				["id"] = CompanyId(index).ToString("D"),
				["name"] = CompanyName(index)
			});
		}

		return CanonicalJson.Sha256(new JsonObject { ["companies"] = companies });
	}

	static string R5PayloadSetSha256()
	{
		var manifest = new JsonObject
		{
			["contentType"] = "application/vnd.masstransit+json",
			["contract"] = "ProductCreated",
			["headerNames"] = new JsonArray("Content-Type"),
			["headerValues"] = new JsonObject { ["Content-Type"] = "application/vnd.masstransit+json" },
			["payloadAlgorithm"] = "sha256-counter-v1",
			["payloadSha256"] = CanonicalJson.Sha256(MessageBody(0)),
			["seed"] = R5Seed
		};
		return CanonicalJson.Sha256(manifest);
	}

	static int SelectCompany(int cycleOrdinal)
	{
		var digest = CanonicalJson.Digest(R3Seed, cycleOrdinal);
		ulong value = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(digest);
		return (int)(value % 256);
	}

	static string Hex(byte[] digest) =>
		Convert.ToHexString(digest.AsSpan(0, 16)).ToLowerInvariant();

	static string HashWithout(JsonObject source, string excluded)
	{
		var copy = (JsonObject)source.DeepClone();
		copy.Remove(excluded);
		return CanonicalJson.Sha256(copy);
	}
}
