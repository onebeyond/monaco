using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Monaco.Eng.ReleaseCandidate;

public enum CollisionKind
{
	Absent,
	Present,
	Reserved,
	Ambiguous
}

public sealed record TagProbe(CollisionKind Kind, string Name, string Sha = "");

public sealed record ReleaseProbe(CollisionKind Kind, bool IsDraft, string Tag);

public sealed record NuGetProbe(CollisionKind Kind, int? StatusCode);

public sealed record PublicationTagProbe(int ToolExit, string Name, string ObjectType, string Sha);

public sealed record WorkflowRunProbe(int ToolExit,
									   string RunId,
									   string RunAttempt,
									   string Workflow,
									   string Event,
									   string Conclusion,
									   string HeadSha,
									   string RecordedPackageId,
									   string RecordedPackageVersion,
									   string RecordedNupkgSha256);

public sealed record PackageIdentity(string CommitSha, string PackageId, string PackageVersion, string NugetVersion, string Tag, string RefName);

public sealed record PackageAcceptance(string FileName, string FullPath, string Sha256, string EmbeddedId, string EmbeddedVersion);

public sealed record AspireJudgment(bool Passed, string FullText);

public sealed record SmokeJudgment(bool Passed, string Detail, IReadOnlyList<string> CompletedChecks);

public sealed record ReleaseManifest(int SchemaVersion,
									 string CommitSha,
									 string PackageId,
									 string PackageVersion,
									 string NupkgFileName,
									 string NupkgSha256,
									 string GithubRunId,
									 int GithubRunAttempt,
									 string Tier3RunId,
									 int Tier3RunAttempt);

public sealed record CandidateEvaluation(string StoredSha,
										 string VerdictSha,
										 string StoredHash,
										 string VerdictHash,
										 int Tier1ExitCode,
										 bool Repacked,
										 string GithubRunId,
										 int GithubRunAttempt,
										 string Tier3RunId,
										 int Tier3RunAttempt,
										 bool SmokePassed,
										 bool AspirePassed,
										 bool VersionsAgree,
										 IReadOnlySet<string> CompletedChecks);

public sealed record CleanupReceipt(string RunId, int RunAttempt, string Tag, string CommitSha, bool Draft);

public static class ReleaseCandidateEngine
{
	public const string PackageId = "Monaco.Template";
	public const string ManifestFileName = "monaco-release-manifest-v1.json";
	public const string DecisionPush = "push";
	public const string DecisionAccepted = "accepted";
	public const string DecisionPoll = "poll";
	public const string DecisionReconcile = "reconcile";
	public const string DecisionReject = "reject";
	public const string PublicationPhaseBefore = "before";
	public const string PublicationPhaseAfter = "after";
	public const int PublicationAttemptLimit = 5;
	public const string ReleaseWorkflowPath = ".github/workflows/release.yml";
	public const string WorkflowDispatchEvent = "workflow_dispatch";
	public const string SuccessConclusion = "success";
	public const string CommitObjectType = "commit";
	public const string DashboardCommand = "aspire dashboard run --otlp-grpc-url http://localhost:4317";
	public const string AspireVersion = "13.4.0";
	public const bool CandidateContentsWrite = true;
	public const bool CandidateHasNuGetApiKey = false;

	public static readonly string[] R1ServiceNames = ["R1.Api", "R1.Worker"];

	public static readonly string[] RequiredChecks =
	[
		"aspire",
		"dashboard",
		"loopback",
		"journey",
		"logs",
		"traces",
		"metrics",
		"tier1",
		"package"
	];

	private static readonly string[] ManifestMembers =
	[
		"schemaVersion",
		"commitSha",
		"packageId",
		"packageVersion",
		"nupkgFileName",
		"nupkgSha256",
		"githubRunId",
		"githubRunAttempt",
		"tier3RunId",
		"tier3RunAttempt"
	];

	private static readonly Regex SemVer = new(
		@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
		RegexOptions.CultureInvariant | RegexOptions.Compiled,
		TimeSpan.FromSeconds(1));

	private static readonly Regex AspireSemVer = new(
		@"(?<![0-9A-Za-z])(?<core>(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))(?<pre>-(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*)?(?<meta>\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?<tail>\.[0-9]+)?",
		RegexOptions.CultureInvariant | RegexOptions.Compiled,
		TimeSpan.FromSeconds(1));

	private static readonly JsonSerializerOptions IdentityJson = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		WriteIndented = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
	};

	public static bool MayCreateTagAndDraft(bool candidateAccepted) =>
		candidateAccepted;

	public static bool TryResolveCommit(string? gitRef, string lsRemoteText, out string sha, out string resolvedRef, out string error)
	{
		sha = "";
		resolvedRef = string.IsNullOrWhiteSpace(gitRef) ? "main" : gitRef.Trim();
		error = "";
		var shas = new List<string>();
		foreach (var raw in lsRemoteText.Split(['\r', '\n']))
		{
			var line = raw.Trim();
			if (line.Length == 0)
				continue;

			var token = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)[0];
			if (token.Length != 40 || !IsLowerHex(token))
			{
				error = "ls-remote did not return one lowercase SHA.";
				return false;
			}

			shas.Add(token);
		}

		if (shas.Count != 1)
		{
			error = shas.Count == 0
						? "ls-remote returned no SHA."
						: "ls-remote returned more than one SHA.";
			return false;
		}

		sha = shas[0];
		return true;
	}

	public static bool TryReadNuspec(string path, out string packageId, out string version, out string error)
	{
		packageId = "";
		version = "";
		error = "";
		try
		{
			var document = XDocument.Load(path);
			packageId = RequiredElement(document, "id");
			version = RequiredElement(document, "version");
		}
		catch (Exception exception) when (exception is IOException or XmlException or InvalidOperationException)
		{
			error = exception.Message;
			return false;
		}

		if (!string.Equals(packageId, PackageId, StringComparison.Ordinal))
		{
			error = $"Package id '{packageId}' is not {PackageId}.";
			return false;
		}

		if (!IsCanonicalSemVer(version))
		{
			error = "NuSpec version is not canonical SemVer.";
			return false;
		}

		return true;
	}

	public static string NormalizeNuGetVersion(string version)
	{
		if (string.IsNullOrWhiteSpace(version))
			return "";

		var trimmed = version.Trim();
		var plus = trimmed.IndexOf('+', StringComparison.Ordinal);
		if (plus >= 0)
			trimmed = trimmed[..plus];

		var dash = trimmed.IndexOf('-', StringComparison.Ordinal);
		if (dash < 0)
			return trimmed;

		return string.Concat(trimmed[..(dash + 1)], trimmed[(dash + 1)..].ToLowerInvariant());
	}

	public static bool VersionsAgree(string nuspecVersion, string fileNameVersion, string embeddedVersion, string tagVersion, string collisionQuery)
	{
		if (!IsCanonicalSemVer(nuspecVersion))
			return false;

		var normalized = NormalizeNuGetVersion(nuspecVersion);
		if (!string.Equals(nuspecVersion, normalized, StringComparison.Ordinal))
			return false;

		return string.Equals(nuspecVersion, fileNameVersion, StringComparison.Ordinal) &&
			   string.Equals(nuspecVersion, embeddedVersion, StringComparison.Ordinal) &&
			   string.Equals(nuspecVersion, tagVersion, StringComparison.Ordinal) &&
			   string.Equals(nuspecVersion, collisionQuery, StringComparison.Ordinal);
	}

	public static bool IsCanonicalSemVer(string version)
	{
		if (string.IsNullOrWhiteSpace(version) || version != version.Trim())
			return false;

		try
		{
			return SemVer.IsMatch(version);
		}
		catch (RegexMatchTimeoutException)
		{
			return false;
		}
	}

	public static TagProbe ClassifyTagProbe(int toolExit, string? state, string? name, string? sha = null)
	{
		if (string.Equals(state, "error", StringComparison.Ordinal))
			return new(CollisionKind.Ambiguous, "");

		if (toolExit != 0)
			return string.Equals(state, "absent", StringComparison.Ordinal)
					   ? new(CollisionKind.Absent, "")
					   : new(CollisionKind.Ambiguous, "");

		if (string.Equals(state, "absent", StringComparison.Ordinal))
			return new(CollisionKind.Absent, "");

		if (string.Equals(state, "present", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(name))
			return new(CollisionKind.Present, name, IsCommitSha(sha) ? sha! : "");

		return new(CollisionKind.Ambiguous, "");
	}

	public static ReleaseProbe ClassifyReleaseProbe(int toolExit, string? state, bool? isDraft, string? tag)
	{
		if (string.Equals(state, "error", StringComparison.Ordinal))
			return new(CollisionKind.Ambiguous, false, "");

		if (toolExit != 0)
			return string.Equals(state, "absent", StringComparison.Ordinal)
					   ? new(CollisionKind.Absent, false, "")
					   : new(CollisionKind.Ambiguous, false, "");

		if (string.Equals(state, "absent", StringComparison.Ordinal))
			return new(CollisionKind.Absent, false, "");

		if (!string.Equals(state, "present", StringComparison.Ordinal) || isDraft is null || string.IsNullOrWhiteSpace(tag))
			return new(CollisionKind.Ambiguous, false, "");

		return new(CollisionKind.Present, isDraft.Value, tag);
	}

	public static NuGetProbe ClassifyNuGetProbe(int toolExit, int? httpStatus)
	{
		if (toolExit != 0 || httpStatus is null)
			return new(CollisionKind.Ambiguous, httpStatus);

		return httpStatus.Value switch
		{
			404 => new(CollisionKind.Absent, httpStatus),
			200 => new(CollisionKind.Present, httpStatus),
			409 => new(CollisionKind.Reserved, httpStatus),
			_ => new(CollisionKind.Ambiguous, httpStatus)
		};
	}

	public static TagProbe ParseTagProbe(string text) =>
		ParseProbe(text, static map =>
						{
							if (!int.TryParse(Value(map, "tool-exit"), out var toolExit))
								return new TagProbe(CollisionKind.Ambiguous, "");

							return ClassifyTagProbe(toolExit, Value(map, "state"), Value(map, "name"), Value(map, "sha"));
						});

	public static ReleaseProbe ParseReleaseProbe(string text) =>
		ParseProbe(text, static map =>
						{
							if (!int.TryParse(Value(map, "tool-exit"), out var toolExit))
								return new ReleaseProbe(CollisionKind.Ambiguous, false, "");

							bool? draft = Value(map, "is-draft") switch
							{
								"true" => true,
								"false" => false,
								_ => null
							};
							return ClassifyReleaseProbe(toolExit, Value(map, "state"), draft, Value(map, "tag"));
						});

	public static NuGetProbe ParseNuGetProbe(string text) =>
		ParseProbe(text, static map =>
						{
							if (!int.TryParse(Value(map, "tool-exit"), out var toolExit))
								return new NuGetProbe(CollisionKind.Ambiguous, null);

							int? status = int.TryParse(Value(map, "http-status"), out var code) ? code : null;
							return ClassifyNuGetProbe(toolExit, status);
						});

	public static bool CanPack(TagProbe tag, ReleaseProbe release, NuGetProbe nuget) =>
		tag.Kind == CollisionKind.Absent &&
		release.Kind == CollisionKind.Absent &&
		nuget.Kind == CollisionKind.Absent;

	public static bool TryAcceptPackageDirectory(string directory, string packageId, string packageVersion, out PackageAcceptance acceptance, out string error)
	{
		acceptance = new("", "", "", "", "");
		error = "";
		if (!string.Equals(packageId, PackageId, StringComparison.Ordinal))
		{
			error = "Package id is not on the allowlist.";
			return false;
		}

		string[] nupkgs;
		string[] symbols;
		try
		{
			if (!Directory.Exists(directory))
			{
				error = "Package directory does not exist.";
				return false;
			}

			nupkgs = Directory.GetFiles(directory, "*.nupkg", SearchOption.TopDirectoryOnly);
			symbols = Directory.GetFiles(directory, "*.snupkg", SearchOption.TopDirectoryOnly);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			error = exception.Message;
			return false;
		}

		if (symbols.Length > 0)
		{
			error = "A symbols package is not allowed.";
			return false;
		}

		if (nupkgs.Length != 1)
		{
			error = $"Expected one nupkg, found {nupkgs.Length}.";
			return false;
		}

		var fullPath = nupkgs[0];
		var fileName = Path.GetFileName(fullPath);
		var expectedName = PackageId + "." + packageVersion + ".nupkg";
		if (!string.Equals(fileName, expectedName, StringComparison.Ordinal) || !IsSafeFileName(fileName))
		{
			error = "Package file name does not match the NuSpec.";
			return false;
		}

		if (!TryReadFileVersion(fileName, out var fileVersion))
		{
			error = "Package file name does not match the NuSpec.";
			return false;
		}

		string embeddedId;
		string embeddedVersion;
		try
		{
			using var archive = ZipFile.OpenRead(fullPath);
			var entries = archive.Entries.Where(entry => entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) &&
														 !entry.FullName.Contains('/', StringComparison.Ordinal) &&
														 !entry.FullName.Contains('\\', StringComparison.Ordinal))
								 .ToArray();
			if (entries.Length != 1)
			{
				error = "Expected one embedded nuspec.";
				return false;
			}

			using var stream = entries[0].Open();
			var document = XDocument.Load(stream);
			embeddedId = RequiredElement(document, "id");
			embeddedVersion = RequiredElement(document, "version");
		}
		catch (Exception exception) when (exception is IOException or InvalidDataException or XmlException or InvalidOperationException)
		{
			error = exception.Message;
			return false;
		}

		if (!string.Equals(embeddedId, packageId, StringComparison.Ordinal) ||
			!string.Equals(embeddedVersion, packageVersion, StringComparison.Ordinal) ||
			!string.Equals(fileVersion, packageVersion, StringComparison.Ordinal))
		{
			error = "Embedded package identity does not match the NuSpec.";
			return false;
		}

		string hash;
		try
		{
			hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fullPath))).ToLowerInvariant();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			error = exception.Message;
			return false;
		}

		if (!IsLowerHex(hash) || hash.Length != 64)
		{
			error = "Package hash is not lowercase SHA-256.";
			return false;
		}

		acceptance = new(fileName, fullPath, hash, embeddedId, embeddedVersion);
		return true;
	}

	public static bool TryReadFileVersion(string fileName, out string version)
	{
		version = "";
		var prefix = PackageId + ".";
		const string suffix = ".nupkg";
		if (!fileName.StartsWith(prefix, StringComparison.Ordinal) || !fileName.EndsWith(suffix, StringComparison.Ordinal))
			return false;

		version = fileName[prefix.Length..^suffix.Length];
		return version.Length > 0 && IsSafeFileName(fileName);
	}

	public static AspireJudgment JudgeAspireVersion(string versionText)
	{
		if (versionText is null)
			return new(false, "");

		MatchCollection matches;
		try
		{
			matches = AspireSemVer.Matches(versionText);
		}
		catch (RegexMatchTimeoutException)
		{
			return new(false, versionText);
		}

		if (matches.Count != 1)
			return new(false, versionText);

		var match = matches[0];
		if (match.Groups["tail"].Success || match.Groups["pre"].Success)
			return new(false, versionText);

		if (!string.Equals(match.Groups["core"].Value, AspireVersion, StringComparison.Ordinal))
			return new(false, versionText);

		return new(true, versionText);
	}

	public static bool JudgeLoopback(string text)
	{
		if (string.IsNullOrWhiteSpace(text))
			return false;

		string? readable = null;
		string? port = null;
		string? addresses = null;
		foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
		{
			var line = raw.Trim();
			var split = line.IndexOf(':', StringComparison.Ordinal);
			if (split <= 0)
				return false;

			var key = line[..split].Trim();
			var value = line[(split + 1)..].Trim();
			switch (key)
			{
				case "readable" when readable is null:
					readable = value;
					break;
				case "port" when port is null:
					port = value;
					break;
				case "addresses" when addresses is null:
					addresses = value;
					break;
				default:
					return false;
			}
		}

		if (!string.Equals(readable, "true", StringComparison.Ordinal) || port != "4317" || string.IsNullOrWhiteSpace(addresses))
			return false;

		var loopback = false;
		foreach (var part in addresses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			if (part is "0.0.0.0" or "*" or "::" or "[::]" or "::0")
				return false;

			if (part is "127.0.0.1" or "::1" or "localhost")
			{
				loopback = true;
				continue;
			}

			return false;
		}

		return loopback;
	}

	public static bool SignalPresent(int exitCode, string? json, string service) =>
		exitCode == 0 && json is not null && JsonContainsServiceRecord(json, service);

	public static bool JsonContainsServiceRecord(string json, string service)
	{
		if (string.IsNullOrWhiteSpace(json))
			return false;

		try
		{
			using var document = JsonDocument.Parse(json);
			return WalkService(document.RootElement, service, inError: false);
		}
		catch (JsonException)
		{
			var found = false;
			var any = false;
			foreach (var raw in json.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
			{
				any = true;
				try
				{
					using var document = JsonDocument.Parse(raw);
					if (WalkService(document.RootElement, service, inError: false))
						found = true;
				}
				catch (JsonException)
				{
					return false;
				}
			}

			return any && found;
		}
	}

	public static SmokeJudgment JudgeSmoke(string evidenceJson, string loopbackText, string aspireVersionText)
	{
		if (string.IsNullOrEmpty(evidenceJson) || evidenceJson.Contains("?t=", StringComparison.Ordinal) || evidenceJson.Contains("X-API-Key", StringComparison.Ordinal))
			return new(false, "Evidence is missing or retains a token.", []);

		JsonDocument document;
		try
		{
			document = JsonDocument.Parse(evidenceJson);
		}
		catch (JsonException exception)
		{
			return new(false, exception.Message, []);
		}

		using (document)
		{
			if (document.RootElement.ValueKind != JsonValueKind.Object)
				return new(false, "Smoke evidence must be an object.", []);

			if (!KnownOnly(document.RootElement,
						   [
							   "shape",
							   "journey",
							   "companyCreated",
							   "companyStatus",
							   "dashboardCommand",
							   "tokenizedUrlEmitted",
							   "bareUrlEmitted",
							   "allowAnonymous",
							   "loopbackPassed",
							   "versionText",
							   "hosts"
						   ]))
				return new(false, "Smoke evidence has an unexpected member.", []);

			if (!TryString(document.RootElement, "shape", out var shape) ||
				!TryString(document.RootElement, "journey", out var journey) ||
				!TryBool(document.RootElement, "companyCreated", out var companyCreated) ||
				!TryExactInt(document.RootElement, "companyStatus", out var companyStatus) ||
				!TryString(document.RootElement, "dashboardCommand", out var command) ||
				!TryBool(document.RootElement, "tokenizedUrlEmitted", out var tokenized) ||
				!TryBool(document.RootElement, "bareUrlEmitted", out var bare) ||
				!TryBool(document.RootElement, "allowAnonymous", out var anonymous) ||
				!TryBool(document.RootElement, "loopbackPassed", out var loopbackPassed) ||
				!TryString(document.RootElement, "versionText", out var versionText) ||
				!document.RootElement.TryGetProperty("hosts", out var hosts) ||
				hosts.ValueKind != JsonValueKind.Array)
				return new(false, "Smoke evidence is incomplete.", []);

			var aspire = JudgeAspireVersion(aspireVersionText);
			var loopback = JudgeLoopback(loopbackText);
			if (!aspire.Passed || !string.Equals(versionText, aspireVersionText, StringComparison.Ordinal))
				return new(false, "Aspire version was not accepted.", []);

			if (!string.Equals(command, DashboardCommand, StringComparison.Ordinal) || anonymous || bare || !tokenized)
				return new(false, "Dashboard command or login evidence was not accepted.", []);

			if (!loopback || !loopbackPassed)
				return new(false, "Loopback receiver was not accepted.", []);

			if (!string.Equals(shape, "R1", StringComparison.Ordinal) ||
				!JourneyAllowed(shape, journey) ||
				!companyCreated ||
				companyStatus != 201)
				return new(false, "LOCAL-FULL-UJ1 did not create a company.", []);

			var seen = new HashSet<string>(StringComparer.Ordinal);
			foreach (var host in hosts.EnumerateArray())
			{
				if (host.ValueKind != JsonValueKind.Object ||
					!KnownOnly(host, ["service", "logExit", "logJson", "traceExit", "traceJson", "hasMetrics"]) ||
					!TryString(host, "service", out var service) ||
					!TryExactInt(host, "logExit", out var logExit) ||
					!TryString(host, "logJson", out var logJson) ||
					!TryExactInt(host, "traceExit", out var traceExit) ||
					!TryString(host, "traceJson", out var traceJson) ||
					!TryBool(host, "hasMetrics", out var hasMetrics) ||
					!seen.Add(service))
					return new(false, "A host signal record is unreadable.", []);

				if (!SignalPresent(logExit, logJson, service) || !SignalPresent(traceExit, traceJson, service) || !hasMetrics)
					return new(false, $"Service '{service}' is missing a log, a trace, or metrics.", []);
			}

			foreach (var service in R1ServiceNames)
			{
				if (!seen.Contains(service))
					return new(false, $"Service '{service}' is missing.", []);
			}

			if (seen.Count != R1ServiceNames.Length)
				return new(false, "Smoke evidence contains an unexpected service.", []);

			return new(true,
					   "",
					   ["aspire", "dashboard", "loopback", "journey", "logs", "traces", "metrics"]);
		}
	}

	public static string? RouteShape(string shape) =>
		shape switch
		{
			"R1" or "R2" or "R7" => "LOCAL-FULL-UJ1",
			"R3" => "LOCAL-R3-LEAN-API",
			"R4" => "LOCAL-R4-PUBLISHER-API",
			"R5" => "REPO-R5-CONSUME",
			"R6" => "REPO-R6-BASELINE",
			_ => null
		};

	public static bool JourneyAllowed(string shape, string journey)
	{
		var route = RouteShape(shape);
		return route is not null && string.Equals(route, journey, StringComparison.Ordinal);
	}

	public static bool GeneratesWorkerFixture(string shape) =>
		shape is "R1" or "R2" or "R7";

	public static bool TryParseManifest(ReadOnlySpan<byte> utf8, out ReleaseManifest manifest, out string error)
	{
		manifest = new(0, "", "", "", "", "", "", 0, "", 0);
		error = "";
		if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
		{
			error = "BOM";
			return false;
		}

		try
		{
			_ = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(utf8);
		}
		catch (DecoderFallbackException)
		{
			error = "utf-8";
			return false;
		}

		var values = new Dictionary<string, JsonToken>(StringComparer.Ordinal);
		var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
		{
			CommentHandling = JsonCommentHandling.Disallow,
			AllowTrailingCommas = false,
			MaxDepth = 8
		});

		try
		{
			if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
			{
				error = "object";
				return false;
			}

			while (reader.Read())
			{
				if (reader.TokenType == JsonTokenType.EndObject)
					break;

				if (reader.TokenType != JsonTokenType.PropertyName)
				{
					error = "property";
					return false;
				}

				var name = reader.GetString() ?? "";
				if (!ManifestMembers.Contains(name, StringComparer.Ordinal))
				{
					error = "extra";
					return false;
				}

				if (values.ContainsKey(name))
				{
					error = "duplicate";
					return false;
				}

				if (!reader.Read())
				{
					error = "value";
					return false;
				}

				if (reader.TokenType == JsonTokenType.Null)
				{
					error = "null";
					return false;
				}

				if (!TryCapture(name, ref reader, out var captured, out error))
					return false;

				values.Add(name, captured);
			}

			if (reader.Read())
			{
				error = "trailing";
				return false;
			}
		}
		catch (JsonException)
		{
			error = "json";
			return false;
		}

		if (values.Count != ManifestMembers.Length)
		{
			error = "missing";
			return false;
		}

		if (!values["schemaVersion"].IsInteger || values["schemaVersion"].Raw != "1")
		{
			error = "schemaVersion";
			return false;
		}

		var commit = values["commitSha"].Text;
		var packageId = values["packageId"].Text;
		var version = values["packageVersion"].Text;
		var fileName = values["nupkgFileName"].Text;
		var hash = values["nupkgSha256"].Text;
		var runId = values["githubRunId"].Text;
		var tier3RunId = values["tier3RunId"].Text;
		if (values["commitSha"].Kind != JsonTokenType.String ||
			values["packageId"].Kind != JsonTokenType.String ||
			values["packageVersion"].Kind != JsonTokenType.String ||
			values["nupkgFileName"].Kind != JsonTokenType.String ||
			values["nupkgSha256"].Kind != JsonTokenType.String ||
			values["githubRunId"].Kind != JsonTokenType.String ||
			values["tier3RunId"].Kind != JsonTokenType.String ||
			!values["githubRunAttempt"].IsInteger ||
			!values["tier3RunAttempt"].IsInteger)
		{
			error = "type";
			return false;
		}

		if (commit.Length != 40 || !IsLowerHex(commit))
		{
			error = "commitSha";
			return false;
		}

		if (!string.Equals(packageId, PackageId, StringComparison.Ordinal))
		{
			error = "packageId";
			return false;
		}

		if (!IsCanonicalSemVer(version))
		{
			error = "packageVersion";
			return false;
		}

		var expectedName = PackageId + "." + version + ".nupkg";
		if (!string.Equals(fileName, expectedName, StringComparison.Ordinal) || !IsSafeFileName(fileName))
		{
			error = "nupkgFileName";
			return false;
		}

		if (hash.Length != 64 || !IsLowerHex(hash))
		{
			error = "nupkgSha256";
			return false;
		}

		if (!IsCanonicalRunId(runId) || !IsCanonicalRunId(tier3RunId))
		{
			error = "runId";
			return false;
		}

		if (values["githubRunAttempt"].Integer < 1 || values["tier3RunAttempt"].Integer < 1)
		{
			error = "runAttempt";
			return false;
		}

		manifest = new(1,
					   commit,
					   packageId,
					   version,
					   fileName,
					   hash,
					   runId,
					   values["githubRunAttempt"].Integer,
					   tier3RunId,
					   values["tier3RunAttempt"].Integer);
		return true;
	}

	public static bool TryWriteManifest(ReleaseManifest manifest, out byte[] utf8, out string error)
	{
		utf8 = [];
		var stream = new MemoryStream();
		using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
		{
			Indented = true,
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
		}))
		{
			writer.WriteStartObject();
			writer.WriteNumber("schemaVersion", manifest.SchemaVersion);
			writer.WriteString("commitSha", manifest.CommitSha);
			writer.WriteString("packageId", manifest.PackageId);
			writer.WriteString("packageVersion", manifest.PackageVersion);
			writer.WriteString("nupkgFileName", manifest.NupkgFileName);
			writer.WriteString("nupkgSha256", manifest.NupkgSha256);
			writer.WriteString("githubRunId", manifest.GithubRunId);
			writer.WriteNumber("githubRunAttempt", manifest.GithubRunAttempt);
			writer.WriteString("tier3RunId", manifest.Tier3RunId);
			writer.WriteNumber("tier3RunAttempt", manifest.Tier3RunAttempt);
			writer.WriteEndObject();
		}

		stream.WriteByte((byte)'\n');
		var bytes = stream.ToArray();
		if (!TryParseManifest(bytes, out var parsed, out error) || parsed != manifest)
		{
			if (error.Length == 0)
				error = "manifest";

			return false;
		}

		utf8 = bytes;
		return true;
	}

	public static bool EvaluateCandidate(CandidateEvaluation evaluation)
	{
		if (evaluation.CompletedChecks is null)
			return false;

		if (!IsLowerHex(evaluation.StoredSha) || evaluation.StoredSha.Length != 40)
			return false;

		if (!IsLowerHex(evaluation.StoredHash) || evaluation.StoredHash.Length != 64)
			return false;

		if (!string.Equals(evaluation.StoredSha, evaluation.VerdictSha, StringComparison.Ordinal) ||
			!string.Equals(evaluation.StoredHash, evaluation.VerdictHash, StringComparison.Ordinal))
			return false;

		if (evaluation.Tier1ExitCode != 0 || evaluation.Repacked)
			return false;

		if (!evaluation.SmokePassed || !evaluation.AspirePassed || !evaluation.VersionsAgree)
			return false;

		if (!IsCanonicalRunId(evaluation.GithubRunId) ||
			!IsCanonicalRunId(evaluation.Tier3RunId) ||
			evaluation.GithubRunAttempt < 1 ||
			evaluation.Tier3RunAttempt < 1)
			return false;

		if (!string.Equals(evaluation.GithubRunId, evaluation.Tier3RunId, StringComparison.Ordinal) ||
			evaluation.GithubRunAttempt != evaluation.Tier3RunAttempt)
			return false;

		foreach (var check in RequiredChecks)
		{
			if (!evaluation.CompletedChecks.Contains(check))
				return false;
		}

		return true;
	}

	public static bool TryReadReceipt(string json, out CleanupReceipt receipt, out string error)
	{
		receipt = new("", 0, "", "", false);
		error = "";
		try
		{
			using var document = JsonDocument.Parse(json);
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object ||
				!KnownOnly(root, ["runId", "runAttempt", "tag", "commitSha", "draft"]) ||
				!TryString(root, "runId", out var runId) ||
				!TryExactInt(root, "runAttempt", out var attempt) ||
				!TryString(root, "tag", out var tag) ||
				!TryString(root, "commitSha", out var sha) ||
				!TryBool(root, "draft", out var draft))
			{
				error = "receipt";
				return false;
			}

			if (!IsCanonicalRunId(runId) || attempt < 1 || tag.Length == 0 || sha.Length != 40 || !IsLowerHex(sha))
			{
				error = "receipt";
				return false;
			}

			receipt = new(runId, attempt, tag, sha, draft);
			return true;
		}
		catch (JsonException exception)
		{
			error = exception.Message;
			return false;
		}
	}

	public static IReadOnlyList<string> PlanCleanup(CleanupReceipt? receipt, string runId, int runAttempt, TagProbe tag, ReleaseProbe release)
	{
		if (receipt is null || tag.Kind == CollisionKind.Ambiguous || release.Kind == CollisionKind.Ambiguous)
			return [];

		if (!string.Equals(receipt.RunId, runId, StringComparison.Ordinal) || receipt.RunAttempt != runAttempt)
			return [];

		var actions = new List<string>();
		if (tag.Kind == CollisionKind.Present &&
			string.Equals(tag.Name, receipt.Tag, StringComparison.Ordinal) &&
			string.Equals(tag.Sha, receipt.CommitSha, StringComparison.Ordinal))
			actions.Add("delete-tag");

		if (release.Kind == CollisionKind.Present &&
			release.IsDraft &&
			string.Equals(release.Tag, receipt.Tag, StringComparison.Ordinal))
			actions.Add("delete-draft");

		return actions;
	}

	public static string WriteIdentity(PackageIdentity identity) =>
		JsonSerializer.Serialize(identity, IdentityJson) + "\n";

	public static bool TryReadIdentity(string json, out PackageIdentity identity, out string error)
	{
		identity = new("", "", "", "", "", "");
		error = "";
		try
		{
			using var document = JsonDocument.Parse(json);
			var root = document.RootElement;
			if (!TryString(root, "commitSha", out var sha) ||
				!TryString(root, "packageId", out var packageId) ||
				!TryString(root, "packageVersion", out var version) ||
				!TryString(root, "nugetVersion", out var nugetVersion) ||
				!TryString(root, "tag", out var tag) ||
				!TryString(root, "refName", out var refName))
			{
				error = "identity";
				return false;
			}

			identity = new(sha, packageId, version, nugetVersion, tag, refName);
			return true;
		}
		catch (JsonException exception)
		{
			error = exception.Message;
			return false;
		}
	}

	public static string WriteAcceptance(PackageAcceptance acceptance) =>
		JsonSerializer.Serialize(acceptance, IdentityJson) + "\n";

	public static bool TryReadAcceptance(string json, out PackageAcceptance acceptance, out string error)
	{
		acceptance = new("", "", "", "", "");
		error = "";
		try
		{
			using var document = JsonDocument.Parse(json);
			var root = document.RootElement;
			if (!TryString(root, "fileName", out var fileName) ||
				!TryString(root, "fullPath", out var fullPath) ||
				!TryString(root, "sha256", out var sha) ||
				!TryString(root, "embeddedId", out var embeddedId) ||
				!TryString(root, "embeddedVersion", out var embeddedVersion))
			{
				error = "acceptance";
				return false;
			}

			acceptance = new(fileName, fullPath, sha, embeddedId, embeddedVersion);
			return true;
		}
		catch (JsonException exception)
		{
			error = exception.Message;
			return false;
		}
	}

	public static bool IsCanonicalRunId(string value)
	{
		if (string.IsNullOrEmpty(value) || value[0] == '0')
			return false;

		foreach (var character in value)
		{
			if (character is < '0' or > '9')
				return false;
		}

		return true;
	}

	public static bool TryReadCheckedManifest(ReadOnlySpan<byte> utf8, out ReleaseManifest manifest, out string error)
	{
		if (!TryParseManifest(utf8, out manifest, out error))
			return false;

		if (!string.Equals(manifest.PackageVersion, NormalizeNuGetVersion(manifest.PackageVersion), StringComparison.Ordinal))
		{
			error = "packageVersion";
			manifest = new(0, "", "", "", "", "", "", 0, "", 0);
			return false;
		}

		return true;
	}

	public static PublicationTagProbe ParsePublicationTagProbe(string text) =>
		ParseProbe(text, static map =>
						{
							if (!int.TryParse(Value(map, "tool-exit"), out var toolExit))
								return new PublicationTagProbe(-1, "", "", "");

							return new PublicationTagProbe(toolExit,
														   Value(map, "name") ?? "",
														   Value(map, "object-type") ?? "",
														   Value(map, "sha") ?? "");
						});

	public static WorkflowRunProbe ParseWorkflowRunProbe(string text) =>
		ParseProbe(text, static map =>
						{
							if (!int.TryParse(Value(map, "tool-exit"), out var toolExit))
								return new WorkflowRunProbe(-1, "", "", "", "", "", "", "", "", "");

							return new WorkflowRunProbe(toolExit,
														Value(map, "run-id") ?? "",
														Value(map, "run-attempt") ?? "",
														Value(map, "workflow") ?? "",
														Value(map, "event") ?? "",
														Value(map, "conclusion") ?? "",
														Value(map, "head-sha") ?? "",
														Value(map, "recorded-package-id") ?? "",
														Value(map, "recorded-package-version") ?? "",
														Value(map, "recorded-nupkg-sha256") ?? "");
						});

	public static string DecidePublication(ReadOnlySpan<byte> manifestUtf8,
										   string packageDirectory,
										   string assetNames,
										   string tagProbe,
										   string candidateRunProbe,
										   string tier3RunProbe,
										   string nugetProbe,
										   string phase,
										   int attempt,
										   string? uploadedContentHash = null,
										   string? servedContentHash = null)
	{
		if (!TryReadCheckedManifest(manifestUtf8, out var manifest, out _))
			return DecisionReject;

		if (!AssetsMatch(assetNames, manifest.NupkgFileName) ||
			!TagMatches(ParsePublicationTagProbe(tagProbe), manifest) ||
			!RunAgrees(ParseWorkflowRunProbe(candidateRunProbe), manifest, manifest.GithubRunId, manifest.GithubRunAttempt) ||
			!RunAgrees(ParseWorkflowRunProbe(tier3RunProbe), manifest, manifest.Tier3RunId, manifest.Tier3RunAttempt) ||
			!IdentityMatches(packageDirectory, manifest))
			return DecisionReject;

		var nuget = ParseNuGetProbe(nugetProbe);
		if (string.Equals(phase, PublicationPhaseBefore, StringComparison.Ordinal))
			return DecideBeforePush(nuget, attempt);

		if (string.Equals(phase, PublicationPhaseAfter, StringComparison.Ordinal))
			return DecideAfterPush(nuget, attempt, uploadedContentHash, servedContentHash);

		return DecisionReject;
	}

	public static string DecidePublicationFromPaths(string manifestPath,
													string packageDirectory,
													string assetNamesPath,
													string tagProbePath,
													string candidateRunProbePath,
													string tier3RunProbePath,
													string nugetProbePath,
													string phase,
													int attempt,
													string? uploadedContentHash = null,
													string? servedContentHash = null) =>
		DecidePublication(File.ReadAllBytes(manifestPath),
						  packageDirectory,
						  File.ReadAllText(assetNamesPath),
						  File.ReadAllText(tagProbePath),
						  File.ReadAllText(candidateRunProbePath),
						  File.ReadAllText(tier3RunProbePath),
						  File.ReadAllText(nugetProbePath),
						  phase,
						  attempt,
						  uploadedContentHash,
						  servedContentHash);

	private static string DecideBeforePush(NuGetProbe nuget, int attempt)
	{
		if (attempt < 1)
			return DecisionReject;

		return nuget.Kind switch
		{
			CollisionKind.Absent => DecisionPush,
			CollisionKind.Present => DecisionReject,
			CollisionKind.Reserved => DecisionReject,
			CollisionKind.Ambiguous => attempt >= PublicationAttemptLimit ? DecisionReconcile : DecisionPoll,
			_ => DecisionReject
		};
	}

	private static string DecideAfterPush(NuGetProbe nuget, int attempt, string? uploadedContentHash, string? servedContentHash)
	{
		if (attempt < 1)
			return DecisionReject;

		if (nuget.Kind == CollisionKind.Present)
		{
			if (!string.IsNullOrEmpty(uploadedContentHash) &&
				string.Equals(uploadedContentHash, servedContentHash, StringComparison.Ordinal))
				return DecisionAccepted;

			return DecisionReconcile;
		}

		return attempt >= PublicationAttemptLimit ? DecisionReconcile : DecisionPoll;
	}

	private static bool AssetsMatch(string assetNames, string nupkgFileName)
	{
		var names = new List<string>();
		foreach (var raw in assetNames.Split(['\r', '\n']))
		{
			var line = raw.Trim();
			if (line.Length == 0)
				continue;

			names.Add(line);
		}

		if (names.Count != 2)
			return false;

		var set = new HashSet<string>(names, StringComparer.Ordinal);
		return set.Count == 2 && set.Contains(ManifestFileName) && set.Contains(nupkgFileName);
	}

	private static bool TagMatches(PublicationTagProbe probe, ReleaseManifest manifest) =>
		probe.ToolExit == 0 &&
		string.Equals(probe.Name, "v" + manifest.PackageVersion, StringComparison.Ordinal) &&
		string.Equals(probe.ObjectType, CommitObjectType, StringComparison.Ordinal) &&
		string.Equals(probe.Sha, manifest.CommitSha, StringComparison.Ordinal);

	private static bool RunAgrees(WorkflowRunProbe probe, ReleaseManifest manifest, string runId, int runAttempt)
	{
		if (probe.ToolExit != 0 ||
			!string.Equals(probe.RunId, runId, StringComparison.Ordinal) ||
			!IsCanonicalRunId(probe.RunId) ||
			!IsCanonicalRunId(probe.RunAttempt))
			return false;

		if (!int.TryParse(probe.RunAttempt, NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) ||
			attempt != runAttempt ||
			!string.Equals(probe.RunAttempt, runAttempt.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
			return false;

		return string.Equals(probe.Workflow, ReleaseWorkflowPath, StringComparison.Ordinal) &&
			   string.Equals(probe.Event, WorkflowDispatchEvent, StringComparison.Ordinal) &&
			   string.Equals(probe.Conclusion, SuccessConclusion, StringComparison.Ordinal) &&
			   string.Equals(probe.HeadSha, manifest.CommitSha, StringComparison.Ordinal) &&
			   string.Equals(probe.RecordedPackageId, manifest.PackageId, StringComparison.Ordinal) &&
			   string.Equals(probe.RecordedPackageVersion, manifest.PackageVersion, StringComparison.Ordinal) &&
			   string.Equals(probe.RecordedNupkgSha256, manifest.NupkgSha256, StringComparison.Ordinal);
	}

	private static bool IdentityMatches(string directory, ReleaseManifest manifest)
	{
		if (!TryAcceptPackageDirectory(directory, manifest.PackageId, manifest.PackageVersion, out var acceptance, out _))
			return false;

		return string.Equals(acceptance.FileName, manifest.NupkgFileName, StringComparison.Ordinal) &&
			   string.Equals(acceptance.Sha256, manifest.NupkgSha256, StringComparison.Ordinal);
	}

	private static bool TryCapture(string name, ref Utf8JsonReader reader, out JsonToken captured, out string error)
	{
		captured = default;
		error = "";
		switch (name)
		{
			case "schemaVersion":
			case "githubRunAttempt":
			case "tier3RunAttempt":
				if (reader.TokenType != JsonTokenType.Number)
				{
					error = "type";
					return false;
				}

				var raw = Encoding.UTF8.GetString(reader.ValueSpan);
				if (!IsCanonicalInteger(raw) || !reader.TryGetInt32(out var integer))
				{
					error = "number";
					return false;
				}

				captured = new(reader.TokenType, raw, "", integer, true);
				return true;
			case "commitSha":
			case "packageId":
			case "packageVersion":
			case "nupkgFileName":
			case "nupkgSha256":
			case "githubRunId":
			case "tier3RunId":
				if (reader.TokenType != JsonTokenType.String)
				{
					error = "type";
					return false;
				}

				captured = new(reader.TokenType, "", reader.GetString() ?? "", 0, false);
				return true;
			default:
				error = "extra";
				return false;
		}
	}

	private static bool IsCanonicalInteger(string raw) =>
		raw.Length > 0 && raw[0] != '0' && raw.All(static character => character is >= '0' and <= '9') ||
		raw == "0";

	private static bool WalkService(JsonElement element, string service, bool inError)
	{
		switch (element.ValueKind)
		{
			case JsonValueKind.Object:
				if (!inError &&
					TryString(element, "key", out var key) &&
					string.Equals(key, "service.name", StringComparison.Ordinal) &&
					AttributeValue(element) == service)
					return true;

				var identity = false;
				foreach (var property in element.EnumerateObject())
				{
					var childError = inError || IsErrorName(property.Name);
					if (!childError &&
						property.Value.ValueKind == JsonValueKind.String &&
						property.Value.GetString() == service &&
						(property.NameEquals("serviceName") || property.NameEquals("service.name") || property.NameEquals("ServiceName")))
						identity = true;

					if (WalkService(property.Value, service, childError))
						return true;
				}

				return identity;
			case JsonValueKind.Array:
				foreach (var item in element.EnumerateArray())
				{
					if (WalkService(item, service, inError))
						return true;
				}

				return false;
			default:
				return false;
		}
	}

	private static string? AttributeValue(JsonElement element)
	{
		if (!element.TryGetProperty("value", out var value))
			return null;

		if (value.ValueKind == JsonValueKind.String)
			return value.GetString();

		if (value.ValueKind == JsonValueKind.Object && TryString(value, "stringValue", out var text))
			return text;

		return null;
	}

	private static bool IsErrorName(string name) =>
		name.Equals("error", StringComparison.OrdinalIgnoreCase) ||
		name.Equals("exception", StringComparison.OrdinalIgnoreCase) ||
		name.Equals("message", StringComparison.OrdinalIgnoreCase) ||
		name.Equals("detail", StringComparison.OrdinalIgnoreCase) ||
		name.Equals("stderr", StringComparison.OrdinalIgnoreCase);

	private static bool KnownOnly(JsonElement element, IReadOnlyList<string> names)
	{
		foreach (var property in element.EnumerateObject())
		{
			if (!names.Contains(property.Name, StringComparer.Ordinal))
				return false;
		}

		return true;
	}

	private static bool TryString(JsonElement element, string name, out string value)
	{
		value = "";
		if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
			return false;

		value = property.GetString() ?? "";
		return true;
	}

	private static bool TryBool(JsonElement element, string name, out bool value)
	{
		value = false;
		if (!element.TryGetProperty(name, out var property) ||
			(property.ValueKind != JsonValueKind.True && property.ValueKind != JsonValueKind.False))
			return false;

		value = property.GetBoolean();
		return true;
	}

	private static bool TryExactInt(JsonElement element, string name, out int value)
	{
		value = 0;
		if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number)
			return false;

		var raw = property.GetRawText();
		if (!IsCanonicalInteger(raw) && raw != "0")
			return false;

		return property.TryGetInt32(out value);
	}

	private static T ParseProbe<T>(string text, Func<Dictionary<string, string>, T> classify)
	{
		var map = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
		{
			var line = raw.Trim();
			var split = line.IndexOf(':', StringComparison.Ordinal);
			if (split <= 0)
				return classify(new Dictionary<string, string>(StringComparer.Ordinal));

			var key = line[..split].Trim();
			if (!map.TryAdd(key, line[(split + 1)..].Trim()))
				return classify(new Dictionary<string, string>(StringComparer.Ordinal));
		}

		return classify(map);
	}

	private static string? Value(Dictionary<string, string> map, string key) =>
		map.TryGetValue(key, out var value) ? value : null;

	private static string RequiredElement(XDocument document, string localName)
	{
		var element = document.Descendants().FirstOrDefault(candidate => candidate.Name.LocalName == localName);
		if (element is null || string.IsNullOrWhiteSpace(element.Value))
			throw new InvalidOperationException($"NuSpec is missing '{localName}'.");

		return element.Value.Trim();
	}

	private static bool IsSafeFileName(string fileName) =>
		fileName.Length > 0 &&
		fileName == Path.GetFileName(fileName) &&
		!fileName.Contains('/', StringComparison.Ordinal) &&
		!fileName.Contains('\\', StringComparison.Ordinal) &&
		!fileName.Contains(':', StringComparison.Ordinal) &&
		!fileName.Contains('%', StringComparison.Ordinal) &&
		!fileName.Contains("..", StringComparison.Ordinal);

	private static bool IsCommitSha(string? value) =>
		value is not null && value.Length == 40 && IsLowerHex(value);

	private static bool IsLowerHex(string value)
	{
		foreach (var character in value)
		{
			if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
				return false;
		}

		return value.Length > 0;
	}

	private readonly record struct JsonToken(JsonTokenType Kind, string Raw, string Text, int Integer, bool IsInteger);
}
