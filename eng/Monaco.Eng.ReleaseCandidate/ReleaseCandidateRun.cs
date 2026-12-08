using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Monaco.Eng.ReleaseCandidate;

public static class ReleaseCandidateRun
{
	public static int Main(string[] args)
	{
		try
		{
			return Execute(args);
		}
		catch (Exception exception)
		{
			Console.Error.WriteLine(exception.Message);
			return 1;
		}
	}

	public static int Execute(string[] args)
	{
		if (args.Length == 0)
			return Fail("Usage: preflight | accept-package | write-manifest | cleanup | smoke | print-json | write-receipt | mark-draft | publish");

		var command = args[0];
		var flags = Flags(args[1..]);
		return command switch
		{
			"preflight" => flags.ContainsKey("--collisions") ? Collisions(flags) : Identity(flags),
			"accept-package" => Accept(flags),
			"write-manifest" => Manifest(flags),
			"cleanup" => Cleanup(flags),
			"smoke" => R1DashboardSmoke.Run(flags),
			"print-json" => PrintJson(flags),
			"write-receipt" => WriteReceipt(flags),
			"mark-draft" => MarkDraft(flags),
			"publish" => Publish(flags),
			_ => Fail($"Unknown command '{command}'.")
		};
	}

	private static int Publish(Dictionary<string, string> flags)
	{
		if (!TryExit(Required(flags, "--attempt"), out var attempt))
		{
			Console.WriteLine(ReleaseCandidateEngine.DecisionReject);
			return 1;
		}

		flags.TryGetValue("--content-hash", out var uploaded);
		flags.TryGetValue("--served-content-hash", out var served);
		var decision = ReleaseCandidateEngine.DecidePublicationFromPaths(Required(flags, "--manifest"),
																		 Required(flags, "--directory"),
																		 Required(flags, "--assets"),
																		 Required(flags, "--tag-probe"),
																		 Required(flags, "--run-probe"),
																		 Required(flags, "--tier3-probe"),
																		 Required(flags, "--nuget-probe"),
																		 Required(flags, "--phase"),
																		 attempt,
																		 uploaded,
																		 served);
		Console.WriteLine(decision);
		return decision is ReleaseCandidateEngine.DecisionPush or ReleaseCandidateEngine.DecisionAccepted ? 0 : 1;
	}

	private static int Identity(Dictionary<string, string> flags)
	{
		var nuspec = Required(flags, "--nuspec");
		var remote = Required(flags, "--ls-remote");
		var output = Required(flags, "--out");
		flags.TryGetValue("--ref", out var gitRef);
		if (!ReleaseCandidateEngine.TryResolveCommit(gitRef, File.ReadAllText(remote), out var sha, out var resolvedRef, out var error))
			return Fail(error);

		if (!ReleaseCandidateEngine.TryReadNuspec(nuspec, out var packageId, out var version, out error))
			return Fail(error);

		var identity = new PackageIdentity(sha,
										   packageId,
										   version,
										   ReleaseCandidateEngine.NormalizeNuGetVersion(version),
										   "v" + version,
										   resolvedRef);
		WriteText(output, ReleaseCandidateEngine.WriteIdentity(identity));
		Console.WriteLine(sha);
		return 0;
	}

	private static int Collisions(Dictionary<string, string> flags)
	{
		var tag = ReleaseCandidateEngine.ParseTagProbe(File.ReadAllText(Required(flags, "--tag-probe")));
		var release = ReleaseCandidateEngine.ParseReleaseProbe(File.ReadAllText(Required(flags, "--release-probe")));
		var nuget = ReleaseCandidateEngine.ParseNuGetProbe(File.ReadAllText(Required(flags, "--nuget-probe")));
		if (!ReleaseCandidateEngine.CanPack(tag, release, nuget))
			return Fail($"Collision preflight failed. tag={tag.Kind} release={release.Kind} nuget={nuget.Kind}");

		Console.WriteLine("can-pack=true");
		return 0;
	}

	private static int Accept(Dictionary<string, string> flags)
	{
		var directory = Required(flags, "--directory");
		var nuspec = Required(flags, "--nuspec");
		var output = Required(flags, "--out");
		if (!ReleaseCandidateEngine.TryReadNuspec(nuspec, out var packageId, out var version, out var error))
			return Fail(error);

		if (!ReleaseCandidateEngine.TryAcceptPackageDirectory(directory, packageId, version, out var acceptance, out error))
			return Fail(error);

		WriteText(output, ReleaseCandidateEngine.WriteAcceptance(acceptance));
		Console.WriteLine(acceptance.Sha256);
		return 0;
	}

	private static int Manifest(Dictionary<string, string> flags)
	{
		if (!ReleaseCandidateEngine.TryReadIdentity(File.ReadAllText(Required(flags, "--identity")), out var identity, out var error))
			return Fail(error);

		if (!ReleaseCandidateEngine.TryReadAcceptance(File.ReadAllText(Required(flags, "--acceptance")), out var acceptance, out error))
			return Fail(error);

		var smokeText = File.ReadAllText(Required(flags, "--smoke"));
		var aspireText = File.ReadAllText(Required(flags, "--aspire-version"));
		var loopbackText = File.ReadAllText(Required(flags, "--loopback"));
		if (!TryExit(Required(flags, "--tier1-exit"), out var tier1Exit))
			return Fail("Tier 1 exit code is not a canonical integer.");

		if (!TryBool(Required(flags, "--repacked"), out var repacked))
			return Fail("Repacked must be true or false.");

		var runId = Required(flags, "--github-run-id");
		var tier3RunId = Required(flags, "--tier3-run-id");
		if (!TryAttempt(Required(flags, "--github-run-attempt"), out var runAttempt) ||
			!TryAttempt(Required(flags, "--tier3-run-attempt"), out var tier3Attempt))
			return Fail("Run attempt is not a canonical positive integer.");

		var output = Required(flags, "--output");
		if (!string.Equals(Path.GetFileName(output), ReleaseCandidateEngine.ManifestFileName, StringComparison.Ordinal))
			return Fail($"Manifest file name must be {ReleaseCandidateEngine.ManifestFileName}.");

		if (!File.Exists(acceptance.FullPath))
			return Fail("Accepted package is missing.");

		var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(acceptance.FullPath))).ToLowerInvariant();
		if (!string.Equals(hash, acceptance.Sha256, StringComparison.Ordinal))
			return Fail("Package bytes changed after hashing.");

		var smoke = ReleaseCandidateEngine.JudgeSmoke(smokeText, loopbackText, aspireText);
		if (!ReleaseCandidateEngine.TryReadFileVersion(acceptance.FileName, out var fileVersion))
			return Fail("Accepted file name is not the allowlisted package.");

		var tagVersion = identity.Tag.Length > 1 && identity.Tag[0] == 'v' ? identity.Tag[1..] : identity.Tag;
		var versions = ReleaseCandidateEngine.VersionsAgree(identity.PackageVersion,
														   fileVersion,
														   acceptance.EmbeddedVersion,
														   tagVersion,
														   identity.NugetVersion);
		var checks = new HashSet<string>(smoke.CompletedChecks, StringComparer.Ordinal);
		if (tier1Exit == 0)
			checks.Add("tier1");

		if (!repacked && string.Equals(hash, acceptance.Sha256, StringComparison.Ordinal))
			checks.Add("package");

		var evaluation = new CandidateEvaluation(identity.CommitSha,
												 identity.CommitSha,
												 acceptance.Sha256,
												 hash,
												 tier1Exit,
												 repacked,
												 runId,
												 runAttempt,
												 tier3RunId,
												 tier3Attempt,
												 smoke.Passed,
												 smoke.Passed,
												 versions,
												 checks);
		var accepted = ReleaseCandidateEngine.EvaluateCandidate(evaluation);
		if (!accepted || !ReleaseCandidateEngine.MayCreateTagAndDraft(accepted))
			return Fail(smoke.Detail.Length == 0 ? "Candidate was not accepted." : smoke.Detail);

		var manifest = new ReleaseManifest(1,
										   identity.CommitSha,
										   identity.PackageId,
										   identity.PackageVersion,
										   acceptance.FileName,
										   acceptance.Sha256,
										   runId,
										   runAttempt,
										   tier3RunId,
										   tier3Attempt);
		if (!ReleaseCandidateEngine.TryWriteManifest(manifest, out var utf8, out error))
			return Fail(error);

		var partial = output + ".partial";
		File.WriteAllBytes(partial, utf8);
		File.Move(partial, output, overwrite: true);
		return 0;
	}

	private static int Cleanup(Dictionary<string, string> flags)
	{
		var runId = Required(flags, "--run-id");
		if (!TryAttempt(Required(flags, "--run-attempt"), out var runAttempt))
			return Fail("Run attempt is not a canonical positive integer.");

		CleanupReceipt? receipt = null;
		var receiptPath = Required(flags, "--receipt");
		if (File.Exists(receiptPath))
		{
			if (!ReleaseCandidateEngine.TryReadReceipt(File.ReadAllText(receiptPath), out var parsed, out _))
				return 0;

			receipt = parsed;
		}

		var tagPath = Required(flags, "--tag-probe");
		var releasePath = Required(flags, "--release-probe");
		var tag = File.Exists(tagPath)
					  ? ReleaseCandidateEngine.ParseTagProbe(File.ReadAllText(tagPath))
					  : new TagProbe(CollisionKind.Ambiguous, "");
		var release = File.Exists(releasePath)
						  ? ReleaseCandidateEngine.ParseReleaseProbe(File.ReadAllText(releasePath))
						  : new ReleaseProbe(CollisionKind.Ambiguous, false, "");
		foreach (var action in ReleaseCandidateEngine.PlanCleanup(receipt, runId, runAttempt, tag, release))
			Console.WriteLine(action);

		return 0;
	}

	private static int PrintJson(Dictionary<string, string> flags)
	{
		using var document = JsonDocument.Parse(File.ReadAllText(Required(flags, "--file")));
		if (!document.RootElement.TryGetProperty(Required(flags, "--property"), out var property))
			return Fail("JSON property is missing.");

		Console.WriteLine(property.ValueKind switch
		{
			JsonValueKind.String => property.GetString(),
			JsonValueKind.True => "true",
			JsonValueKind.False => "false",
			JsonValueKind.Number => property.GetRawText(),
			_ => throw new InvalidOperationException("JSON property is not a string, boolean, or number.")
		});
		return 0;
	}

	private static int WriteReceipt(Dictionary<string, string> flags)
	{
		if (!ReleaseCandidateEngine.TryReadIdentity(File.ReadAllText(Required(flags, "--identity")), out var identity, out var error))
			return Fail(error);

		var runId = Required(flags, "--run-id");
		if (!TryAttempt(Required(flags, "--run-attempt"), out var attempt))
			return Fail("Run attempt is not a canonical positive integer.");

		WriteText(Required(flags, "--out"), ReceiptJson(runId, attempt, identity.Tag, identity.CommitSha, draft: false));
		return 0;
	}

	private static int MarkDraft(Dictionary<string, string> flags)
	{
		var path = Required(flags, "--receipt");
		if (!ReleaseCandidateEngine.TryReadReceipt(File.ReadAllText(path), out var receipt, out var error))
			return Fail(error);

		WriteText(path, ReceiptJson(receipt.RunId, receipt.RunAttempt, receipt.Tag, receipt.CommitSha, draft: true));
		return 0;
	}

	private static string ReceiptJson(string runId, int attempt, string tag, string sha, bool draft)
	{
		using var stream = new MemoryStream();
		using (var writer = new Utf8JsonWriter(stream))
		{
			writer.WriteStartObject();
			writer.WriteString("runId", runId);
			writer.WriteNumber("runAttempt", attempt);
			writer.WriteString("tag", tag);
			writer.WriteString("commitSha", sha);
			writer.WriteBoolean("draft", draft);
			writer.WriteEndObject();
		}

		return System.Text.Encoding.UTF8.GetString(stream.ToArray()) + "\n";
	}

	private static Dictionary<string, string> Flags(string[] args)
	{
		var map = new Dictionary<string, string>(StringComparer.Ordinal);
		for (var index = 0; index < args.Length; index++)
		{
			var token = args[index];
			if (!token.StartsWith("--", StringComparison.Ordinal))
				throw new InvalidOperationException($"Unexpected argument '{token}'.");

			if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
			{
				map.Add(token, "");
				continue;
			}

			map.Add(token, args[++index]);
		}

		return map;
	}

	private static string Required(Dictionary<string, string> flags, string name) =>
		flags.TryGetValue(name, out var value)
			? value
			: throw new InvalidOperationException($"Missing {name}.");

	private static bool TryExit(string text, out int code) =>
		int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out code) &&
		string.Equals(text, code.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

	private static bool TryAttempt(string text, out int attempt) =>
		TryExit(text, out attempt) && attempt >= 1 && ReleaseCandidateEngine.IsCanonicalRunId(text);

	private static bool TryBool(string text, out bool value)
	{
		if (string.Equals(text, "true", StringComparison.Ordinal))
		{
			value = true;
			return true;
		}

		if (string.Equals(text, "false", StringComparison.Ordinal))
		{
			value = false;
			return true;
		}

		value = false;
		return false;
	}

	private static void WriteText(string path, string text)
	{
		var partial = path + ".partial";
		File.WriteAllText(partial, text);
		File.Move(partial, path, overwrite: true);
	}

	private static int Fail(string message)
	{
		Console.Error.WriteLine(message);
		return 1;
	}
}
