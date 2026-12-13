using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AwesomeAssertions;
using Monaco.Eng.Tier1;
using NuGet.Common;
using NuGet.Packaging;
using NuGet.Packaging.Signing;
using NuGet.Versioning;
using Xunit;

namespace Monaco.Eng.ReleaseCandidate.Tests;

[ExcludeFromCodeCoverage]
public sealed class ReleaseCandidateEngineTests
{
	private const string Sha = "0123456789abcdef0123456789abcdef01234567";
	private const string OtherSha = "fedcba9876543210fedcba9876543210fedcba98";
	private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
	private const string Version = "2.8.0";

	[Fact(DisplayName = "A missing ref resolves main and one SHA is stored")]
	public void Ref_ResolvesOneSha()
	{
		var line = Sha + "\trefs/heads/main\n";
		ReleaseCandidateEngine.TryResolveCommit(null, line, out var sha, out var resolved, out _).Should().BeTrue();
		sha.Should().Be(Sha);
		resolved.Should().Be("main");
		ReleaseCandidateEngine.TryResolveCommit("  ", line, out _, out resolved, out _).Should().BeTrue();
		resolved.Should().Be("main");
		ReleaseCandidateEngine.TryResolveCommit("main", line, out sha, out _, out _).Should().BeTrue();
		sha.Should().Be(Sha);
	}

	[Fact(DisplayName = "Zero or two SHAs fail before checkout")]
	public void Ref_ZeroOrTwoShasFail()
	{
		ReleaseCandidateEngine.TryResolveCommit("main", "", out _, out _, out var error).Should().BeFalse();
		error.Should().Contain("no SHA");
		var two = Sha + "\trefs/heads/main\n" + OtherSha + "\trefs/heads/main\n";
		ReleaseCandidateEngine.TryResolveCommit("main", two, out _, out _, out error).Should().BeFalse();
		error.Should().Contain("more than one");
	}

	[Fact(DisplayName = "Collisions fail before pack")]
	public void Collisions_FailClosed()
	{
		var absentTag = ReleaseCandidateEngine.ClassifyTagProbe(0, "absent", null);
		var absentRelease = ReleaseCandidateEngine.ClassifyReleaseProbe(1, "absent", null, null);
		var absentNuget = ReleaseCandidateEngine.ClassifyNuGetProbe(0, 404);
		ReleaseCandidateEngine.CanPack(absentTag, absentRelease, absentNuget).Should().BeTrue();

		ReleaseCandidateEngine.CanPack(ReleaseCandidateEngine.ClassifyTagProbe(0, "present", "v2.8.0"), absentRelease, absentNuget).Should().BeFalse();
		ReleaseCandidateEngine.CanPack(absentTag, ReleaseCandidateEngine.ClassifyReleaseProbe(0, "present", true, "v2.8.0"), absentNuget).Should().BeFalse();
		ReleaseCandidateEngine.CanPack(absentTag, absentRelease, ReleaseCandidateEngine.ClassifyNuGetProbe(0, 200)).Should().BeFalse();
		ReleaseCandidateEngine.CanPack(absentTag, absentRelease, ReleaseCandidateEngine.ClassifyNuGetProbe(0, 409)).Should().BeFalse();
		ReleaseCandidateEngine.CanPack(absentTag, absentRelease, ReleaseCandidateEngine.ClassifyNuGetProbe(28, null)).Should().BeFalse();
		ReleaseCandidateEngine.CanPack(absentTag, absentRelease, ReleaseCandidateEngine.ClassifyNuGetProbe(0, 500)).Should().BeFalse();
	}

	[Fact(DisplayName = "preflight --collisions rejects a present tag and a NuGet error")]
	public void PreflightCollisions_ExecutesProbeFiles()
	{
		var root = Temp();
		try
		{
			var tag = Path.Combine(root, "tag.txt");
			var release = Path.Combine(root, "release.txt");
			var nuget = Path.Combine(root, "nuget.txt");
			File.WriteAllText(tag, "tool-exit: 0\nstate: present\nname: v2.8.0\n");
			File.WriteAllText(release, "tool-exit: 1\nstate: absent\n");
			File.WriteAllText(nuget, "tool-exit: 0\nhttp-status: 404\n");
			ReleaseCandidateRun.Execute(["preflight", "--collisions", "--tag-probe", tag, "--release-probe", release, "--nuget-probe", nuget])
							   .Should().Be(1);

			File.WriteAllText(tag, "tool-exit: 0\nstate: absent\n");
			File.WriteAllText(nuget, "tool-exit: 28\nhttp-status:\n");
			ReleaseCandidateRun.Execute(["preflight", "--collisions", "--tag-probe", tag, "--release-probe", release, "--nuget-probe", nuget])
							   .Should().Be(1);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "Package output with the wrong count, a foreign nupkg, or a symbols package has no hash")]
	public void PackageOutput_FailsBeforeHash()
	{
		var root = Temp();
		try
		{
			ReleaseCandidateEngine.TryAcceptPackageDirectory(root, ReleaseCandidateEngine.PackageId, Version, out _, out _).Should().BeFalse();
			WritePackage(root, "Monaco.Template.2.8.0.nupkg", Version);
			WritePackage(root, "Monaco.Template.2.8.1.nupkg", "2.8.1");
			ReleaseCandidateEngine.TryAcceptPackageDirectory(root, ReleaseCandidateEngine.PackageId, Version, out var acceptance, out _).Should().BeFalse();
			acceptance.Sha256.Should().BeEmpty();

			var foreign = Temp();
			WritePackage(foreign, "Other.1.0.0.nupkg", "1.0.0", "Other");
			ReleaseCandidateEngine.TryAcceptPackageDirectory(foreign, ReleaseCandidateEngine.PackageId, Version, out acceptance, out _).Should().BeFalse();
			acceptance.Sha256.Should().BeEmpty();

			var symbols = Temp();
			WritePackage(symbols, "Monaco.Template.2.8.0.nupkg", Version);
			File.WriteAllBytes(Path.Combine(symbols, "Monaco.Template.2.8.0.snupkg"), [0x50, 0x4B]);
			ReleaseCandidateEngine.TryAcceptPackageDirectory(symbols, ReleaseCandidateEngine.PackageId, Version, out acceptance, out _).Should().BeFalse();
			acceptance.Sha256.Should().BeEmpty();

			var wrongId = Temp();
			WritePackage(wrongId, "Monaco.Template.2.8.0.nupkg", Version, "Other");
			ReleaseCandidateEngine.TryAcceptPackageDirectory(wrongId, ReleaseCandidateEngine.PackageId, Version, out acceptance, out _).Should().BeFalse();
			acceptance.Sha256.Should().BeEmpty();

			var wrongVersion = Temp();
			WritePackage(wrongVersion, "Monaco.Template.2.8.0.nupkg", "9.9.9");
			ReleaseCandidateEngine.TryAcceptPackageDirectory(wrongVersion, ReleaseCandidateEngine.PackageId, Version, out acceptance, out _).Should().BeFalse();
			acceptance.Sha256.Should().BeEmpty();
			Directory.Delete(foreign, recursive: true);
			Directory.Delete(symbols, recursive: true);
			Directory.Delete(wrongId, recursive: true);
			Directory.Delete(wrongVersion, recursive: true);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "Versions that NuGet would normalize do not agree")]
	public void Normalization_FailsWhenNuGetWouldChangeTheVersion()
	{
		ReleaseCandidateEngine.NormalizeNuGetVersion("2.8.0-RC.1").Should().Be("2.8.0-rc.1");
		ReleaseCandidateEngine.NormalizeNuGetVersion("2.8.0+build").Should().Be("2.8.0");
		ReleaseCandidateEngine.VersionsAgree(Version, Version, Version, Version, Version).Should().BeTrue();
		ReleaseCandidateEngine.VersionsAgree("2.8.0-RC.1", "2.8.0-RC.1", "2.8.0-RC.1", "2.8.0-RC.1", "2.8.0-RC.1").Should().BeFalse();
		ReleaseCandidateEngine.VersionsAgree("2.8.0+build", "2.8.0", "2.8.0", "2.8.0", "2.8.0").Should().BeFalse();
		ReleaseCandidateEngine.VersionsAgree(Version, "2.8.1", Version, Version, Version).Should().BeFalse();
	}

	[Fact(DisplayName = "Aspire 13.4.0 passes and every other core fails")]
	public void AspireVersion_AcceptsOnlyThePinnedCore()
	{
		ReleaseCandidateEngine.JudgeAspireVersion("13.4.0").Passed.Should().BeTrue();
		ReleaseCandidateEngine.JudgeAspireVersion("Aspire CLI 13.4.0\n").Passed.Should().BeTrue();
		var metadata = ReleaseCandidateEngine.JudgeAspireVersion("13.4.0+build.9");
		metadata.Passed.Should().BeTrue();
		metadata.FullText.Should().Be("13.4.0+build.9");
		ReleaseCandidateEngine.JudgeAspireVersion("13.4.0-preview.1").Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeAspireVersion("13.4.1").Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeAspireVersion("13.4.0.1").Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeAspireVersion("13.4.0 13.4.0").Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeAspireVersion("").Passed.Should().BeFalse();
	}

	[Fact(DisplayName = "The dashboard smoke requires a tokenized loopback URL")]
	public void Dashboard_RejectsBareUrlAndAnonymous()
	{
		var version = "13.4.0";
		var loopback = "readable: true\nport: 4317\naddresses: 127.0.0.1\n";
		var passing = Evidence(version, command: ReleaseCandidateEngine.DashboardCommand, tokenized: true, bare: false, anonymous: false);
		ReleaseCandidateEngine.JudgeSmoke(passing, loopback, version).Passed.Should().BeTrue();
		ReleaseCandidateEngine.JudgeSmoke(Evidence(version, command: ReleaseCandidateEngine.DashboardCommand, tokenized: false, bare: false, anonymous: false), loopback, version)
							  .Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeSmoke(Evidence(version, command: ReleaseCandidateEngine.DashboardCommand, tokenized: true, bare: true, anonymous: false), loopback, version)
							  .Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeSmoke(Evidence(version, command: ReleaseCandidateEngine.DashboardCommand, tokenized: true, bare: false, anonymous: true), loopback, version)
							  .Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeSmoke(Evidence(version + "?t=secret"), loopback, version + "?t=secret").Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeLoopback("readable: false\n").Should().BeFalse();
		ReleaseCandidateEngine.JudgeLoopback("readable: true\nport: 4317\naddresses: 0.0.0.0\n").Should().BeFalse();
		ReleaseCandidateEngine.JudgeLoopback("readable: true\nport: 4317\naddresses: 127.0.0.1,0.0.0.0\n").Should().BeFalse();
		ReleaseCandidateEngine.JudgeLoopback("").Should().BeFalse();
	}

	[Fact(DisplayName = "Metrics, logs, and traces fail closed for one missing service signal")]
	public void MetricsAndSignals_FailWhenOneServiceIsMissing()
	{
		var version = "13.4.0";
		var loopback = "readable: true\nport: 4317\naddresses: 127.0.0.1\n";
		ReleaseCandidateEngine.JudgeSmoke(Evidence(version, logService: "R1.Api", logExit: 0, logJson: "{\"error\":\"R1.Api\"}"), loopback, version)
							  .Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeSmoke(Evidence(version, traceService: "R1.Worker", traceExit: 1), loopback, version)
							  .Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeSmoke(Evidence(version, metricsService: "R1.Api", hasMetrics: false), loopback, version)
							  .Passed.Should().BeFalse();
		ReleaseCandidateEngine.JudgeSmoke(Evidence(version, omitService: "R1.Worker"), loopback, version)
							  .Passed.Should().BeFalse();
		ReleaseCandidateEngine.SignalPresent(0, "{\"error\":\"failed R1.Api\"}", "R1.Api").Should().BeFalse();
		ReleaseCandidateEngine.SignalPresent(1, ServiceJson("R1.Api"), "R1.Api").Should().BeFalse();
		ReleaseCandidateEngine.SignalPresent(0, ServiceJson("R1.Api"), "R1.Api").Should().BeTrue();
	}

	[Fact(DisplayName = "Shape routing keeps UJ-1 on full shapes and does not generate an R5 or R6 fixture")]
	public void ShapeRouting_MatchesTheMatrix()
	{
		ReleaseCandidateEngine.RouteShape("R1").Should().Be("LOCAL-FULL-UJ1");
		ReleaseCandidateEngine.RouteShape("R2").Should().Be("LOCAL-FULL-UJ1");
		ReleaseCandidateEngine.RouteShape("R7").Should().Be("LOCAL-FULL-UJ1");
		ReleaseCandidateEngine.RouteShape("R3").Should().Be("LOCAL-R3-LEAN-API");
		ReleaseCandidateEngine.RouteShape("R4").Should().Be("LOCAL-R4-PUBLISHER-API");
		ReleaseCandidateEngine.RouteShape("R5").Should().Be("REPO-R5-CONSUME");
		ReleaseCandidateEngine.RouteShape("R6").Should().Be("REPO-R6-BASELINE");
		ReleaseCandidateEngine.JourneyAllowed("R3", "LOCAL-FULL-UJ1").Should().BeFalse();
		ReleaseCandidateEngine.JourneyAllowed("R4", "LOCAL-FULL-UJ1").Should().BeFalse();
		ReleaseCandidateEngine.JourneyAllowed("R5", "LOCAL-FULL-UJ1").Should().BeFalse();
		ReleaseCandidateEngine.JourneyAllowed("R1", "LOCAL-FULL-UJ1").Should().BeTrue();
		ReleaseCandidateEngine.GeneratesWorkerFixture("R5").Should().BeFalse();
		ReleaseCandidateEngine.GeneratesWorkerFixture("R6").Should().BeFalse();
		ReleaseCandidateEngine.GeneratesWorkerFixture("R1").Should().BeTrue();
		ReleaseCandidateEngine.JudgeSmoke(Evidence("13.4.0", shape: "R3", journey: "LOCAL-FULL-UJ1"), Loopback(), "13.4.0")
							  .Passed.Should().BeFalse();
	}

	[Fact(DisplayName = "Tier 3 binding fails closed on exit, repack, attempt, hash, and a missing check")]
	public void Tier3Binding_FailsClosed()
	{
		ReleaseCandidateEngine.EvaluateCandidate(PassingEvaluation()).Should().BeTrue();
		ReleaseCandidateEngine.EvaluateCandidate(PassingEvaluation() with { Tier1ExitCode = 1 }).Should().BeFalse();
		ReleaseCandidateEngine.EvaluateCandidate(PassingEvaluation() with { Repacked = true }).Should().BeFalse();
		ReleaseCandidateEngine.EvaluateCandidate(PassingEvaluation() with { Tier3RunAttempt = 2 }).Should().BeFalse();
		ReleaseCandidateEngine.EvaluateCandidate(PassingEvaluation() with { Tier3RunId = "1234567891" }).Should().BeFalse();
		ReleaseCandidateEngine.EvaluateCandidate(PassingEvaluation() with { VerdictSha = OtherSha }).Should().BeFalse();
		ReleaseCandidateEngine.EvaluateCandidate(PassingEvaluation() with { VerdictHash = new string('a', 64) }).Should().BeFalse();
		var checks = new HashSet<string>(ReleaseCandidateEngine.RequiredChecks, StringComparer.Ordinal);
		checks.Remove("metrics");
		ReleaseCandidateEngine.EvaluateCandidate(PassingEvaluation() with { CompletedChecks = checks }).Should().BeFalse();
		ReleaseCandidateEngine.MayCreateTagAndDraft(false).Should().BeFalse();
		ReleaseCandidateEngine.MayCreateTagAndDraft(true).Should().BeTrue();
		ReleaseCandidateEngine.CandidateHasNuGetApiKey.Should().BeFalse();
		ReleaseCandidateEngine.CandidateContentsWrite.Should().BeTrue();
	}

	[Fact(DisplayName = "The manifest accepts one ten-field document and rejects the closed failures")]
	public void Manifest_AcceptsOnceAndRejectsTheRest()
	{
		var bytes = ManifestBytes();
		ReleaseCandidateEngine.TryParseManifest(bytes, out var manifest, out _).Should().BeTrue();
		manifest.SchemaVersion.Should().Be(1);
		manifest.Tier3RunId.Should().Be(manifest.GithubRunId);
		ReleaseCandidateEngine.TryWriteManifest(manifest, out var round, out _).Should().BeTrue();
		round[0].Should().NotBe(0xEF);
		ReleaseCandidateEngine.TryParseManifest(round, out var again, out _).Should().BeTrue();
		again.Should().Be(manifest);

		var separate = manifest with { Tier3RunId = "1234567891" };
		ReleaseCandidateEngine.TryWriteManifest(separate, out var separateBytes, out _).Should().BeTrue();
		ReleaseCandidateEngine.TryParseManifest(separateBytes, out _, out _).Should().BeTrue();

		Reject(With(bytes, "\"schemaVersion\": 1", "\"schemaVersion\": 1, \"schemaVersion\": 1"));
		Reject(Encoding.UTF8.GetBytes("{\"schemaVersion\":1}"));
		Reject(With(bytes, "\"packageVersion\": \"2.8.0\"", "\"packageVersion\": \"2.8.0\", \"note\": \"x\""));
		Reject(With(bytes, "\"commitSha\": \"" + Sha + "\"", "\"commitSha\": null"));
		Reject(With(bytes, "\"schemaVersion\": 1", "\"schemaVersion\": \"1\""));
		Reject(With(bytes, "\"schemaVersion\"", "\"SchemaVersion\""));
		var bom = new byte[bytes.Length + 3];
		bom[0] = 0xEF;
		bom[1] = 0xBB;
		bom[2] = 0xBF;
		bytes.CopyTo(bom, 3);
		Reject(bom);
		Reject([0x7B, 0xFF, 0x7D]);
		Reject(With(bytes, "\"packageVersion\": \"2.8.0\"", "\"packageVersion\": \"2.8\""));
		Reject(With(bytes, "\"githubRunId\": \"1234567890\"", "\"githubRunId\": \"0123456789\""));
		Reject(With(bytes, "\"githubRunId\": \"1234567890\"", "\"githubRunId\": \"0\""));
		Reject(With(bytes, "\"githubRunAttempt\": 1", "\"githubRunAttempt\": -1"));
		Reject(With(bytes, "\"githubRunAttempt\": 1", "\"githubRunAttempt\": 0"));
		Reject(With(bytes, "\"githubRunAttempt\": 1", "\"githubRunAttempt\": 1.5"));
	}

	[Fact(DisplayName = "Cleanup deletes only the tag and draft this attempt recorded")]
	public void Cleanup_DeletesOnlyTheRecordedPair()
	{
		var receipt = new CleanupReceipt("1234567890", 1, "v2.8.0", Sha, false);
		var tag = new TagProbe(CollisionKind.Present, "v2.8.0", Sha);
		var draft = new ReleaseProbe(CollisionKind.Present, true, "v2.8.0");
		ReleaseCandidateEngine.PlanCleanup(receipt, "1234567890", 1, tag, draft).Should().Equal("delete-tag", "delete-draft");
		ReleaseCandidateEngine.PlanCleanup(null, "1234567890", 1, tag, draft).Should().BeEmpty();
		ReleaseCandidateEngine.PlanCleanup(receipt, "1234567890", 1, new TagProbe(CollisionKind.Present, "v9.9.9", Sha), draft).Should().Equal("delete-draft");
		ReleaseCandidateEngine.PlanCleanup(receipt, "1234567890", 1, new TagProbe(CollisionKind.Present, "v2.8.0", OtherSha), draft).Should().Equal("delete-draft");
		ReleaseCandidateEngine.PlanCleanup(receipt, "1234567890", 1, tag, new ReleaseProbe(CollisionKind.Present, false, "v2.8.0"))
							  .Should().Equal("delete-tag");
		ReleaseCandidateEngine.PlanCleanup(receipt, "1234567890", 1, new TagProbe(CollisionKind.Ambiguous, ""), draft).Should().BeEmpty();
		ReleaseCandidateEngine.PlanCleanup(receipt, "999", 1, tag, draft).Should().BeEmpty();
		ReleaseCandidateEngine.ClassifyReleaseProbe(0, "present", null, "v2.8.0").Kind.Should().Be(CollisionKind.Ambiguous);
	}

	[Fact(DisplayName = "Cleanup exits 1 and prints nothing when the receipt is unreadable")]
	public void Cleanup_UnreadableReceiptExitsWithoutDeletes()
	{
		var root = Temp();
		var previous = Console.Out;
		var stdout = new StringWriter();
		try
		{
			var receipt = Path.Combine(root, "receipt.json");
			var tag = Path.Combine(root, "tag.txt");
			var release = Path.Combine(root, "release.txt");
			File.WriteAllText(receipt, "not-a-receipt\n");
			Console.SetOut(stdout);
			ReleaseCandidateRun.Execute(["cleanup", "--receipt", receipt, "--run-id", "1234567890", "--run-attempt", "1", "--tag-probe", tag, "--release-probe", release])
							   .Should().Be(1);
			stdout.ToString().Should().NotContain("delete-tag");
			stdout.ToString().Should().NotContain("delete-draft");
		}
		finally
		{
			Console.SetOut(previous);
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "PlanCleanup with another run id deletes nothing")]
	public void PlanCleanup_DifferentRunIdDeletesNothing()
	{
		var receipt = new CleanupReceipt("1234567890", 1, "v2.8.0", Sha, true);
		ReleaseCandidateEngine.PlanCleanup(receipt,
										   "1234567891",
										   1,
										   new TagProbe(CollisionKind.Present, "v2.8.0"),
										   new ReleaseProbe(CollisionKind.Present, true, "v2.8.0"))
							  .Should().BeEmpty();
	}

	[Fact(DisplayName = "Cleanup stdout deletes a matching receipt and stays empty for another run")]
	public void CleanupStdout_MatchesReceiptAndIgnoresAnotherRun()
	{
		var root = Temp();
		var previous = Console.Out;
		var stdout = new StringWriter();
		try
		{
			var receipt = Path.Combine(root, "receipt.json");
			var tag = Path.Combine(root, "tag.txt");
			var release = Path.Combine(root, "release.txt");
			File.WriteAllText(receipt,
							  $$"""
							  {"runId":"1234567890","runAttempt":1,"tag":"v2.8.0","commitSha":"{{Sha}}","draft":false}
							  """);
			File.WriteAllText(tag, "tool-exit: 0\nstate: present\nname: v2.8.0\nsha: " + Sha + "\n");
			File.WriteAllText(release, "tool-exit: 0\nstate: present\nis-draft: true\ntag: v2.8.0\n");
			Console.SetOut(stdout);
			ReleaseCandidateRun.Execute(["cleanup", "--receipt", receipt, "--run-id", "1234567890", "--run-attempt", "1", "--tag-probe", tag, "--release-probe", release])
							   .Should().Be(0);
			Lines(stdout).Should().Equal("delete-tag", "delete-draft");
			stdout.GetStringBuilder().Clear();
			ReleaseCandidateRun.Execute(["cleanup", "--receipt", receipt, "--run-id", "1234567891", "--run-attempt", "1", "--tag-probe", tag, "--release-probe", release])
							   .Should().Be(0);
			Lines(stdout).Should().BeEmpty();
		}
		finally
		{
			Console.SetOut(previous);
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "The published job pushes after the decision and the candidate steps stay in order")]
	public void Workflow_CandidateOrderAndPublishedJobFailsClosed()
	{
		var release = File.ReadAllText(FindRepoFile(Path.Combine(".github", "workflows", "release.yml")));
		var smoke = File.ReadAllText(FindRepoFile(Path.Combine("eng", "Monaco.Eng.ReleaseCandidate", "R1DashboardSmoke.cs")));
		var candidate = Job(release, "candidate");
		var published = Job(release, "published");
		var names = StepNames(candidate);
		var expected = new[]
		{
			"Resolve commit",
			"Preflight collisions",
			"Create package",
			"Hash package",
			"Install Aspire CLI",
			"R1 dashboard smoke",
			"Run Tier 1",
			"Write manifest",
			"Write cleanup receipt",
			"Push tag",
			"Create draft release",
			"Record draft release",
			"Check draft assets"
		};
		var index = -1;
		foreach (var name in expected)
		{
			var found = names.IndexOf(name);
			found.Should().BeGreaterThan(index);
			index = found;
		}

		candidate.Should().Contain("ubuntu-24.04");
		candidate.Should().Contain("group: monaco-template-release");
		candidate.Should().Contain("cancel-in-progress: false");
		candidate.Should().Contain("contents: write");
		candidate.Should().Contain("curl -sSL https://aspire.dev/install.sh | bash -s -- --version \"13.4.0\"");
		candidate.Should().Contain("nugetVersion");
		candidate.Should().Contain("--max-time 60");
		candidate.Should().Contain("steps.tier1.outputs.exit");
		candidate.Should().NotContain("--tier1-exit 0");
		candidate.Should().Contain("eng/Monaco.Eng.Tier1/Monaco.Eng.Tier1.csproj -- --package");
		candidate.Should().Contain("-- smoke");
		candidate.Should().NotContain("python");
		candidate.Should().Contain("if: failure()");
		IndexOf(names, "Write cleanup receipt").Should().BeLessThan(IndexOf(names, "Push tag"));
		IndexOf(names, "Create draft release").Should().BeLessThan(IndexOf(names, "Record draft release"));
		IndexOf(names, "Record draft release").Should().BeLessThan(IndexOf(names, "Check draft assets"));

		var publishedNames = StepNames(published);
		var publishedOrder = new[]
		{
			"Setup .NET SDK",
			"Download release assets",
			"Record tag and runs",
			"Decide publication",
			"Push package",
			"Confirm registry"
		};
		index = -1;
		foreach (var name in publishedOrder)
		{
			var found = publishedNames.IndexOf(name);
			found.Should().BeGreaterThan(index);
			index = found;
		}

		published.Should().Contain("ubuntu-24.04");
		published.Should().Contain("timeout-minutes: 40");
		published.Should().Contain("contents: read");
		published.Should().Contain("actions: read");
		published.Should().Contain("group: monaco-template-release");
		published.Should().Contain("cancel-in-progress: false");
		published.Should().Contain("github.sha");
		published.Should().Contain("manifest-field");
		published.Should().Contain("https://api.nuget.org/v3/index.json");
		published.Should().Contain("https://api.nuget.org/v3-flatcontainer/monaco.template/");
		published.Should().Contain("--max-time 60");
		published.Should().Contain("sleep 60");
		published.Should().NotContain("actions/checkout");
		published.Should().NotContain("nuget pack");
		published.Should().NotContain("dotnet pack");
		published.Should().NotContain("--skip-duplicate");
		published.Should().Contain("dotnet nuget push");

		var recordAt = published.IndexOf("- name: Record tag and runs", StringComparison.Ordinal);
		var decideAt = published.IndexOf("- name: Decide publication", StringComparison.Ordinal);
		var pushAt = published.IndexOf("- name: Push package", StringComparison.Ordinal);
		var confirmAt = published.IndexOf("- name: Confirm registry", StringComparison.Ordinal);
		var recordBody = published[recordAt..decideAt];
		var decideBody = published[decideAt..pushAt];
		var pushBody = published[pushAt..confirmAt];
		var confirmBody = published[confirmAt..];
		recordBody.IndexOf("manifest-field", StringComparison.Ordinal).Should().BeLessThan(recordBody.IndexOf("gh api", StringComparison.Ordinal));
		recordBody.Should().NotContain("curl");
		decideBody.IndexOf("manifest-field", StringComparison.Ordinal).Should().BeLessThan(decideBody.IndexOf("curl ", StringComparison.Ordinal));
		decideBody.Should().Contain("--phase before");
		decideBody.Should().NotContain("dotnet nuget push");
		decideBody.Should().NotContain("NUGET_API_KEY");
		pushBody.Should().Contain("dotnet nuget push");
		pushBody.Should().Contain("secrets.NUGET_API_KEY");
		pushBody.Should().Contain("https://api.nuget.org/v3/index.json");
		pushBody.Should().NotContain("--skip-duplicate");
		confirmBody.Should().Contain("--phase after");
		confirmBody.Should().Contain("content-hash");
		confirmBody.Should().Contain("sleep 60");
		confirmBody.Should().NotContain("dotnet nuget push");
		confirmBody.Should().NotContain("NUGET_API_KEY");
		candidate.Should().NotContain("dotnet nuget push");
		candidate.Should().NotContain("NUGET_API_KEY");
		release.Should().NotContain("observability-characterization");
		release.Should().NotContain("nuget_api_key");

		var jobsAt = release.IndexOf("\njobs:", StringComparison.Ordinal);
		jobsAt.Should().BeGreaterThan(0);
		var triggers = release[..jobsAt];
		triggers.Should().Contain("on:");
		triggers.Should().Contain("workflow_dispatch:");
		triggers.IndexOf("workflow_dispatch:", StringComparison.Ordinal).Should().BeGreaterThan(triggers.IndexOf("on:", StringComparison.Ordinal));
		triggers.Should().Contain("\n  release:");
		triggers.Should().Contain("types: [published]");
		triggers.IndexOf("types: [published]", StringComparison.Ordinal).Should().BeGreaterThan(triggers.IndexOf("\n  release:", StringComparison.Ordinal));
		candidate.Should().Contain("if: github.event_name == 'workflow_dispatch'");
		published.Should().Contain("if: github.event_name == 'release'");

		var createDraftAt = candidate.IndexOf("- name: Create draft release", StringComparison.Ordinal);
		var recordDraftAt = candidate.IndexOf("- name: Record draft release", StringComparison.Ordinal);
		createDraftAt.Should().BeGreaterThanOrEqualTo(0);
		recordDraftAt.Should().BeGreaterThan(createDraftAt);
		var createDraftBody = candidate[createDraftAt..recordDraftAt];
		createDraftBody.Should().Contain("gh release create");
		createDraftBody.Should().Contain("--draft");

		var pushGate = decideBody.IndexOf("if [ \"$decision\" = \"push\" ] && [ \"$status_code\" -eq 0 ]; then", StringComparison.Ordinal);
		pushGate.Should().BeGreaterThanOrEqualTo(0);
		var exitOk = decideBody.IndexOf("exit 0", StringComparison.Ordinal);
		exitOk.Should().BeGreaterThan(pushGate);
		var pollGate = decideBody.IndexOf("if [ \"$decision\" != \"poll\" ] || [ \"$attempt\" -ge 5 ]; then", StringComparison.Ordinal);
		pollGate.Should().BeGreaterThan(exitOk);
		decideBody.IndexOf("exit 1", pollGate, StringComparison.Ordinal).Should().BeGreaterThan(pollGate);

		var cleanupAt = candidate.IndexOf("- name: Cleanup candidate", StringComparison.Ordinal);
		cleanupAt.Should().BeGreaterThanOrEqualTo(0);
		var cleanupBody = candidate[cleanupAt..];
		var deleteTagGate = cleanupBody.IndexOf("grep -qx 'delete-tag'", StringComparison.Ordinal);
		deleteTagGate.Should().BeGreaterThanOrEqualTo(0);
		var deleteTagPush = cleanupBody.IndexOf("git push origin \":refs/tags/${tag}\"", StringComparison.Ordinal);
		deleteTagPush.Should().BeGreaterThan(deleteTagGate);
		var deleteDraftGate = cleanupBody.IndexOf("grep -qx 'delete-draft'", StringComparison.Ordinal);
		deleteDraftGate.Should().BeGreaterThan(deleteTagPush);
		cleanupBody.IndexOf("gh release delete", StringComparison.Ordinal).Should().BeGreaterThan(deleteDraftGate);

		smoke.Should().Contain("InstallAndGenerateShapeAsync");
		smoke.Should().Contain("mssql-server-image.lock.json");
		smoke.Should().Contain("provenanceTag");
		smoke.Should().NotContain("2022-CU14");
		smoke.Should().Contain("rabbitmq:3.11");
		smoke.Should().Contain("mcr.microsoft.com/azure-storage/azurite:3.28.0");
		smoke.Should().Contain("quay.io/keycloak/keycloak:25.0.6");
		smoke.Should().Contain("ConnectionStrings__AppDbContext");
		smoke.Should().Contain("MessageBus__RabbitMQ__Host");
		smoke.Should().Contain("BlobStorage__ConnectionString");
		smoke.Should().Contain("SSO__Authority");
		smoke.Should().Contain("OTEL_EXPORTER_OTLP_ENDPOINT");
		smoke.Should().Contain("aspire dashboard run --otlp-grpc-url http://localhost:4317");
		smoke.Should().Contain("\"otel\", kind, \"--format\", \"Json\"");
		smoke.Should().Contain("/api/telemetry/validateToken");
		smoke.Should().Contain("/api/telemetry/resources");
		smoke.Should().Contain("/api/v1/Companies");
		smoke.Should().Contain("database update");
		smoke.Should().Contain("LOCAL-FULL-UJ1");
		smoke.Should().Contain("hasMetrics");
	}

	[Fact(DisplayName = "A supplied package is selected without packing")]
	public async Task SuppliedPackage_MissingNupkgAndSymbolsFile_DoNotPack()
	{
		var root = Temp();
		try
		{
			var missing = Path.Combine(root, "missing.nupkg");
			Tier1Run.TrySelectPackage(["--package", missing], out var selected).Should().BeTrue();
			selected.Should().Be(missing);
			Tier1Run.TrySelectPackage([], out _).Should().BeFalse();
			var missingSession = Tier1Session.LiveFromPackage(root, missing);
			var act = async () => await missingSession.Provision(root, "tier1", CancellationToken.None);
			await act.Should().ThrowAsync<FileNotFoundException>();

			var symbols = Path.Combine(root, "Monaco.Template.2.8.0.snupkg");
			await File.WriteAllBytesAsync(symbols, [0x50, 0x4B]);
			Tier1Run.TrySelectPackage(["--package", symbols], out var symbolsPath).Should().BeTrue();
			var symbolsSession = Tier1Session.LiveFromPackage(root, symbolsPath);
			var symbolsAct = async () => await symbolsSession.Provision(root, "tier1", CancellationToken.None);
			await symbolsAct.Should().ThrowAsync<InvalidOperationException>();

			var zip = Path.Combine(root, "Monaco.Template.2.8.0.zip");
			await File.WriteAllBytesAsync(zip, [0x50, 0x4B]);
			var zipSession = Tier1Session.LiveFromPackage(root, zip);
			var zipAct = async () => await zipSession.Provision(root, "tier1", CancellationToken.None);
			await zipAct.Should().ThrowAsync<InvalidOperationException>();
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "write-manifest stores the ten fields only after the candidate is accepted")]
	public void WriteManifest_WritesOnlyAfterAcceptance()
	{
		var root = Temp();
		try
		{
			var packageDir = Path.Combine(root, "pkg");
			Directory.CreateDirectory(packageDir);
			WritePackage(packageDir, "Monaco.Template.2.8.0.nupkg", Version);
			var nuspec = WriteNuspec(root);
			var remote = Path.Combine(root, "ls-remote.txt");
			File.WriteAllText(remote, Sha + "\trefs/heads/main\n");
			var identity = Path.Combine(root, "identity.json");
			var acceptance = Path.Combine(root, "acceptance.json");
			ReleaseCandidateRun.Execute(["preflight", "--nuspec", nuspec, "--ls-remote", remote, "--out", identity]).Should().Be(0);
			ReleaseCandidateRun.Execute(["accept-package", "--directory", packageDir, "--nuspec", nuspec, "--out", acceptance]).Should().Be(0);
			var version = Path.Combine(root, "aspire.txt");
			File.WriteAllText(version, "13.4.0");
			var loopback = Path.Combine(root, "loopback.txt");
			File.WriteAllText(loopback, Loopback());
			var smoke = Path.Combine(root, "smoke.json");
			File.WriteAllText(smoke, Evidence("13.4.0"));
			var manifest = Path.Combine(root, ReleaseCandidateEngine.ManifestFileName);
			var args = new List<string>
			{
				"write-manifest",
				"--identity", identity,
				"--acceptance", acceptance,
				"--smoke", smoke,
				"--aspire-version", version,
				"--loopback", loopback,
				"--tier1-exit", "0",
				"--repacked", "false",
				"--github-run-id", "1234567890",
				"--github-run-attempt", "1",
				"--tier3-run-id", "1234567890",
				"--tier3-run-attempt", "1",
				"--output", manifest
			};
			ReleaseCandidateRun.Execute([.. args]).Should().Be(0);
			ReleaseCandidateEngine.TryParseManifest(File.ReadAllBytes(manifest), out var document, out _).Should().BeTrue();
			document.NupkgSha256.Should().HaveLength(64);
			document.CommitSha.Should().Be(Sha);
			File.Delete(manifest);
			args[args.IndexOf("--tier1-exit") + 1] = "1";
			ReleaseCandidateRun.Execute([.. args]).Should().Be(1);
			File.Exists(manifest).Should().BeFalse();
			args[args.IndexOf("--tier1-exit") + 1] = "0";
			File.WriteAllText(smoke, Evidence("13.4.0", companyStatus: 500));
			ReleaseCandidateRun.Execute([.. args]).Should().Be(1);
			File.Exists(manifest).Should().BeFalse();
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "Publication accepts exactly the manifest and its nupkg")]
	public void Publication_AssetsAcceptTheExactPair()
	{
		var root = Temp();
		try
		{
			var ready = ReadyRelease(root);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(ReleaseCandidateEngine.DecisionPush);
			var swapped = ready.FileName + "\n" + ReleaseCandidateEngine.ManifestFileName + "\n";
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, assets: swapped).Should().Be(ReleaseCandidateEngine.DecisionPush);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, assets: ReleaseCandidateEngine.ManifestFileName + "\n").Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, assets: ready.Assets + "notes.txt\n").Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, assets: ReleaseCandidateEngine.ManifestFileName + "\nOther.1.0.0.nupkg\n").Should().Be(ReleaseCandidateEngine.DecisionReject);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "Publication rejects a manifest the closed parser rejects")]
	public void Publication_ManifestRejectsClosedFailures()
	{
		var root = Temp();
		try
		{
			var ready = ReadyRelease(root);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(ReleaseCandidateEngine.DecisionPush);
			var bytes = ready.Manifest;
			RejectPublication(root, ready, With(bytes, "\"schemaVersion\": 1", "\"schemaVersion\": 1, \"schemaVersion\": 1"));
			RejectPublication(root, ready, Encoding.UTF8.GetBytes("{\"schemaVersion\":1}"));
			RejectPublication(root, ready, With(bytes, "\"packageVersion\": \"2.8.0\"", "\"packageVersion\": \"2.8.0\", \"note\": \"x\""));
			RejectPublication(root, ready, With(bytes, "\"commitSha\": \"" + Sha + "\"", "\"commitSha\": null"));
			var bom = new byte[bytes.Length + 3];
			bom[0] = 0xEF;
			bom[1] = 0xBB;
			bom[2] = 0xBF;
			bytes.CopyTo(bom, 3);
			RejectPublication(root, ready, bom);
			RejectPublication(root, ready, With(bytes, "\"packageVersion\": \"2.8.0\"", "\"packageVersion\": \"2.8\""));
			RejectPublication(root, ready, With(bytes, "\"githubRunId\": \"1234567890\"", "\"githubRunId\": \"0123456789\""));
			var prerelease = Written("2.8.0-RC.1");
			ReleaseCandidateEngine.TryParseManifest(prerelease, out _, out _).Should().BeTrue();
			RejectPublication(root, ready, prerelease);
			var metadata = Written("2.8.0+build");
			ReleaseCandidateEngine.TryParseManifest(metadata, out _, out _).Should().BeTrue();
			RejectPublication(root, ready, metadata);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "Publication accepts the same run or a separate Tier 3 run")]
	public void Publication_RunsAcceptSameOrSeparateTier3()
	{
		var root = Temp();
		try
		{
			var ready = ReadyRelease(root);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(ReleaseCandidateEngine.DecisionPush);
			var separate = ReadyRelease(root, "1234567891", 2);
			Decide(root, separate, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(ReleaseCandidateEngine.DecisionPush);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, run: RunText("1234567890", 1, ready.Hash, conclusion: "failure")).Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, run: RunText("1234567890", 1, ready.Hash, ev: "push")).Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, run: RunText("1234567890", 1, ready.Hash, workflow: ".github/workflows/other.yml")).Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, run: RunText("1234567890", 1, ready.Hash, sha: OtherSha)).Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, run: RunText("1234567890", 2, ready.Hash)).Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, separate, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, tier3: RunText("1234567891", 1, separate.Hash)).Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, run: RunText("1234567890", 1, new string('a', 64))).Should().Be(ReleaseCandidateEngine.DecisionReject);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "Publication accepts only a commit tag at the manifest SHA")]
	public void Publication_TagRequiresACommitObject()
	{
		var root = Temp();
		try
		{
			var ready = ReadyRelease(root);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(ReleaseCandidateEngine.DecisionPush);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, tag: TagText(objectType: "tag")).Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, tag: TagText(name: "v9.9.9")).Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, tag: TagText(sha: OtherSha)).Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, tag: TagText(toolExit: 1)).Should().Be(ReleaseCandidateEngine.DecisionReject);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "Publication accepts one matching nupkg and rejects a second package, symbols, or a different hash")]
	public void Publication_IdentityRequiresTheManifestBytes()
	{
		var root = Temp();
		try
		{
			var ready = ReadyRelease(root);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(ReleaseCandidateEngine.DecisionPush);
			var directory = Path.Combine(root, "pkg");
			WritePackage(directory, "Monaco.Template.2.8.1.nupkg", "2.8.1");
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(ReleaseCandidateEngine.DecisionReject);
			File.Delete(Path.Combine(directory, "Monaco.Template.2.8.1.nupkg"));
			File.WriteAllBytes(Path.Combine(directory, "Monaco.Template.2.8.0.snupkg"), [0x50, 0x4B]);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(ReleaseCandidateEngine.DecisionReject);
			File.Delete(Path.Combine(directory, "Monaco.Template.2.8.0.snupkg"));
			var mismatched = new ReleaseManifest(1,
												 Sha,
												 ReleaseCandidateEngine.PackageId,
												 Version,
												 ready.FileName,
												 new string('a', 64),
												 "1234567890",
												 1,
												 "1234567890",
												 1);
			ReleaseCandidateEngine.TryWriteManifest(mismatched, out var bytes, out var error).Should().BeTrue(error);
			var recorded = new string('a', 64);
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, manifest: bytes, run: RunText("1234567890", 1, recorded), tier3: RunText("1234567890", 1, recorded))
				.Should().Be(ReleaseCandidateEngine.DecisionReject);
			File.Delete(Path.Combine(directory, ready.FileName));
			WritePackage(directory, ready.FileName, Version, "Other");
			Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(ReleaseCandidateEngine.DecisionReject);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "Before the push, only an absent package may push")]
	public void Publication_BeforePushPollsOnlyAnUnclearRegistry()
	{
		var root = Temp();
		try
		{
			var ready = ReadyRelease(root);
			var before = ReleaseCandidateEngine.PublicationPhaseBefore;
			Decide(root, ready, NugetText(404), before, 1).Should().Be(ReleaseCandidateEngine.DecisionPush);
			Decide(root, ready, NugetText(200), before, 1, uploaded: "same", served: "same").Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(409), before, 1, uploaded: "same", served: "same").Should().Be(ReleaseCandidateEngine.DecisionReject);
			Decide(root, ready, NugetText(null, 28), before, 1).Should().Be(ReleaseCandidateEngine.DecisionPoll);
			Decide(root, ready, NugetText(500), before, 1).Should().Be(ReleaseCandidateEngine.DecisionPoll);
			Decide(root, ready, NugetText(500), before, 4).Should().Be(ReleaseCandidateEngine.DecisionPoll);
			Decide(root, ready, NugetText(500), before, 5).Should().Be(ReleaseCandidateEngine.DecisionReconcile);
			Decide(root, ready, NugetText(null, 28), before, 5).Should().Be(ReleaseCandidateEngine.DecisionReconcile);
			Decide(root, ready, NugetText(404), before, 0).Should().Be(ReleaseCandidateEngine.DecisionReject);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "After the push, a matching content hash is acceptance and nothing is pushed again")]
	public void Publication_AfterPushAcceptsTheContentHash()
	{
		var root = Temp();
		try
		{
			var ready = ReadyRelease(root);
			var after = ReleaseCandidateEngine.PublicationPhaseAfter;
			Decide(root, ready, NugetText(200), after, 1, uploaded: "hash-a", served: "hash-a").Should().Be(ReleaseCandidateEngine.DecisionAccepted);
			Decide(root, ready, NugetText(200), after, 5, uploaded: "hash-a", served: "hash-a").Should().Be(ReleaseCandidateEngine.DecisionAccepted);
			Decide(root, ready, NugetText(200), after, 1, uploaded: "hash-a", served: "hash-b").Should().Be(ReleaseCandidateEngine.DecisionReconcile);
			Decide(root, ready, NugetText(200), after, 1).Should().Be(ReleaseCandidateEngine.DecisionReconcile);
			Decide(root, ready, NugetText(404), after, 1).Should().Be(ReleaseCandidateEngine.DecisionPoll);
			Decide(root, ready, NugetText(409), after, 1).Should().Be(ReleaseCandidateEngine.DecisionPoll);
			Decide(root, ready, NugetText(500), after, 1).Should().Be(ReleaseCandidateEngine.DecisionPoll);
			Decide(root, ready, NugetText(404), after, 4).Should().Be(ReleaseCandidateEngine.DecisionPoll);
			Decide(root, ready, NugetText(404), after, 5).Should().Be(ReleaseCandidateEngine.DecisionReconcile);
			Decide(root, ready, NugetText(409), after, 5).Should().Be(ReleaseCandidateEngine.DecisionReconcile);
			Decide(root, ready, NugetText(null, 28), after, 5).Should().Be(ReleaseCandidateEngine.DecisionReconcile);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "A publisher retry pushes only while NuGet is still absent")]
	public void Publication_RetryPushesOnlyWhileTheVersionIsAbsent()
	{
		var root = Temp();
		try
		{
			var ready = ReadyRelease(root);
			var before = ReleaseCandidateEngine.PublicationPhaseBefore;
			Decide(root, ready, NugetText(404), before, 1).Should().Be(ReleaseCandidateEngine.DecisionPush);
			Decide(root, ready, NugetText(404), before, 1).Should().Be(ReleaseCandidateEngine.DecisionPush);
			Decide(root, ready, NugetText(200), before, 1, uploaded: "hash-a", served: "hash-a").Should().Be(ReleaseCandidateEngine.DecisionReject);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "publish prints one word and exits only for push or accepted")]
	public void Publication_CommandPrintsOneWord()
	{
		var root = Temp();
		var previous = Console.Out;
		var stdout = new StringWriter();
		try
		{
			var ready = ReadyRelease(root);
			Console.SetOut(stdout);
			PublishCommand(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(0);
			Lines(stdout).Should().Equal(ReleaseCandidateEngine.DecisionPush);
			stdout.GetStringBuilder().Clear();
			PublishCommand(root, ready, NugetText(200), ReleaseCandidateEngine.PublicationPhaseAfter, 1, "hash-a", "hash-a").Should().Be(0);
			Lines(stdout).Should().Equal(ReleaseCandidateEngine.DecisionAccepted);
			stdout.GetStringBuilder().Clear();
			PublishCommand(root, ready, NugetText(200), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(1);
			Lines(stdout).Should().Equal(ReleaseCandidateEngine.DecisionReject);
			stdout.GetStringBuilder().Clear();
			PublishCommand(root, ready, NugetText(500), ReleaseCandidateEngine.PublicationPhaseBefore, 1).Should().Be(1);
			Lines(stdout).Should().Equal(ReleaseCandidateEngine.DecisionPoll);
			stdout.GetStringBuilder().Clear();
			PublishCommand(root, ready, NugetText(200), ReleaseCandidateEngine.PublicationPhaseAfter, 1, "hash-a", "hash-b").Should().Be(1);
			Lines(stdout).Should().Equal(ReleaseCandidateEngine.DecisionReconcile);
		}
		finally
		{
			Console.SetOut(previous);
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact(DisplayName = "The harness-free publisher rejects a bad fixture and the content hash ignores the signature")]
	public async Task HarnessFree_RejectsAndContentHashIgnoresTheSignature()
	{
		var root = Temp();
		try
		{
			var manifest = Path.Combine(root, "manifest.json");
			var assets = Path.Combine(root, "assets.txt");
			var tag = Path.Combine(root, "tag.txt");
			var run = Path.Combine(root, "run.txt");
			var tier3 = Path.Combine(root, "tier3.txt");
			var nuget = Path.Combine(root, "nuget.txt");
			var directory = Path.Combine(root, "pkg");
			Directory.CreateDirectory(directory);
			await File.WriteAllTextAsync(manifest, "{");
			await File.WriteAllTextAsync(assets, ReleaseCandidateEngine.ManifestFileName + "\n");
			await File.WriteAllTextAsync(tag, "tool-exit: 1\n");
			await File.WriteAllTextAsync(run, "tool-exit: 1\n");
			await File.WriteAllTextAsync(tier3, "tool-exit: 1\n");
			await File.WriteAllTextAsync(nuget, "tool-exit: 0\nhttp-status: 404\n");
			var rejected = await RunHarnessAsync("publish",
												  "--manifest", manifest,
												  "--directory", directory,
												  "--assets", assets,
												  "--tag-probe", tag,
												  "--run-probe", run,
												  "--tier3-probe", tier3,
												  "--nuget-probe", nuget,
												  "--phase", "before",
												  "--attempt", "1");
			rejected.ExitCode.Should().Be(1, rejected.Stderr + rejected.Stdout);
			LastLine(rejected.Stdout).Should().Be(ReleaseCandidateEngine.DecisionReject);

			var ready = ReadyRelease(root);
			var pushed = await HarnessPublish(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1);
			pushed.ExitCode.Should().Be(0, pushed.Stderr + pushed.Stdout);
			LastLine(pushed.Stdout).Should().Be(ReleaseCandidateEngine.DecisionPush);
			var accepted = await HarnessPublish(root, ready, NugetText(200), ReleaseCandidateEngine.PublicationPhaseAfter, 1, "hash-a", "hash-a");
			accepted.ExitCode.Should().Be(0, accepted.Stderr + accepted.Stdout);
			LastLine(accepted.Stdout).Should().Be(ReleaseCandidateEngine.DecisionAccepted);
			var manifestPath = Path.Combine(root, "manifest.json");
			var versionField = await RunHarnessAsync("manifest-field", "--manifest", manifestPath, "--property", "packageVersion");
			versionField.ExitCode.Should().Be(0, versionField.Stderr + versionField.Stdout);
			LastLine(versionField.Stdout).Should().Be(Version);
			var fileField = await RunHarnessAsync("manifest-field", "--manifest", manifestPath, "--property", "nupkgFileName");
			fileField.ExitCode.Should().Be(0, fileField.Stderr + fileField.Stdout);
			LastLine(fileField.Stdout).Should().Be(ready.FileName);

			var package = Path.Combine(root, "Monaco.Template.2.8.0.nupkg");
			WriteSignablePackage(package);
			var before = await File.ReadAllBytesAsync(package);
			var unsigned = await RunHarnessAsync("content-hash", "--nupkg", package);
			unsigned.ExitCode.Should().Be(0, unsigned.Stderr);
			var contentHash = LastLine(unsigned.Stdout);
			contentHash.Should().NotBeNullOrWhiteSpace();
			(await File.ReadAllBytesAsync(package)).Should().Equal(before);

			var signedPath = Path.Combine(root, "signed.nupkg");
			await SignCopyAsync(package, signedPath);
			var signedBytes = await File.ReadAllBytesAsync(signedPath);
			Convert.ToHexString(SHA256.HashData(signedBytes)).Should().NotBe(Convert.ToHexString(SHA256.HashData(before)));
			var signed = await RunHarnessAsync("content-hash", "--nupkg", signedPath);
			signed.ExitCode.Should().Be(0, signed.Stderr);
			LastLine(signed.Stdout).Should().Be(contentHash);
			(await File.ReadAllBytesAsync(package)).Should().Equal(before);
			var other = Path.Combine(root, "Monaco.Template.other.nupkg");
			WriteSignablePackage(other, "different-bytes");
			var otherHash = await RunHarnessAsync("content-hash", "--nupkg", other);
			otherHash.ExitCode.Should().Be(0, otherHash.Stderr);
			LastLine(otherHash.Stdout).Should().NotBe(contentHash);

			var candidateProject = await File.ReadAllTextAsync(FindRepoFile(Path.Combine("eng", "Monaco.Eng.ReleaseCandidate", "Monaco.Eng.ReleaseCandidate.csproj")));
			candidateProject.Should().Contain("Monaco.Eng.GeneratedShapeHarness");
			candidateProject.Should().NotContain("NuGet.Packaging");
			var publisherProject = await File.ReadAllTextAsync(FindRepoFile(Path.Combine("eng", "Monaco.Eng.SameBitPublish", "Monaco.Eng.SameBitPublish.csproj")));
			publisherProject.Should().Contain("NuGet.Packaging");
			publisherProject.Should().Contain("ReleaseCandidateEngine.cs");
			publisherProject.Should().NotContain("GeneratedShapeHarness");
			var solution = await File.ReadAllTextAsync(FindRepoFile(Path.Combine("eng", "Monaco.Eng.slnx")));
			solution.Should().Contain("Monaco.Eng.SameBitPublish/Monaco.Eng.SameBitPublish.csproj");
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	private static string[] Lines(StringWriter writer) =>
		writer.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

	private static string Evidence(string version,
								   string shape = "R1",
								   string journey = "LOCAL-FULL-UJ1",
								   string? command = null,
								   bool tokenized = true,
								   bool bare = false,
								   bool anonymous = false,
								   string? logService = null,
								   int? logExit = null,
								   string? logJson = null,
								   string? traceService = null,
								   int? traceExit = null,
								   string? metricsService = null,
								   bool hasMetrics = true,
								   string? omitService = null,
								   int companyStatus = 201)
	{
		var hosts = ReleaseCandidateEngine.R1ServiceNames
										   .Where(service => service != omitService)
										   .Select(service => new
										   {
											   service,
											   logExit = service == logService ? logExit ?? 0 : 0,
											   logJson = service == logService ? logJson ?? ServiceJson(service) : ServiceJson(service),
											   traceExit = service == traceService ? traceExit ?? 0 : 0,
											   traceJson = ServiceJson(service),
											   hasMetrics = service == metricsService ? hasMetrics : true
										   })
										   .ToArray();

		return JsonSerializer.Serialize(new
		{
			shape,
			journey,
			companyCreated = companyStatus == 201,
			companyStatus,
			dashboardCommand = command ?? ReleaseCandidateEngine.DashboardCommand,
			tokenizedUrlEmitted = tokenized,
			bareUrlEmitted = bare,
			allowAnonymous = anonymous,
			loopbackPassed = true,
			versionText = version,
			hosts
		});
	}

	private static string ServiceJson(string service) =>
		JsonSerializer.Serialize(new
		{
			resourceLogs = new[]
			{
				new
				{
					resource = new
					{
						attributes = new[]
						{
							new { key = "service.name", value = new { stringValue = service } }
						}
					}
				}
			}
		});

	private static string Loopback() =>
		"readable: true\nport: 4317\naddresses: 127.0.0.1\n";

	private static CandidateEvaluation PassingEvaluation() =>
		new(Sha,
			Sha,
			Hash,
			Hash,
			0,
			false,
			"1234567890",
			1,
			"1234567890",
			1,
			true,
			true,
			true,
			new HashSet<string>(ReleaseCandidateEngine.RequiredChecks, StringComparer.Ordinal));

	private static byte[] ManifestBytes()
	{
		var manifest = new ReleaseManifest(1,
										   Sha,
										   ReleaseCandidateEngine.PackageId,
										   Version,
										   "Monaco.Template.2.8.0.nupkg",
										   Hash,
										   "1234567890",
										   1,
										   "1234567890",
										   1);
		ReleaseCandidateEngine.TryWriteManifest(manifest, out var bytes, out var error).Should().BeTrue(error);
		return bytes;
	}

	private static byte[] With(byte[] bytes, string oldText, string newText)
	{
		var text = Encoding.UTF8.GetString(bytes).Replace(oldText, newText, StringComparison.Ordinal);
		return Encoding.UTF8.GetBytes(text);
	}

	private static void Reject(byte[] bytes) =>
		ReleaseCandidateEngine.TryParseManifest(bytes, out _, out _).Should().BeFalse();

	private static void WritePackage(string directory, string fileName, string version, string packageId = "Monaco.Template")
	{
		Directory.CreateDirectory(directory);
		var path = Path.Combine(directory, fileName);
		using var stream = File.Create(path);
		using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
		var entry = archive.CreateEntry(packageId + ".nuspec");
		using var writer = new StreamWriter(entry.Open());
		writer.Write(new XDocument(new XElement("package",
												new XElement("metadata",
															 new XElement("id", packageId),
															 new XElement("version", version)))));
	}

	private static string WriteNuspec(string directory)
	{
		var path = Path.Combine(directory, "Monaco.Template.nuspec");
		File.WriteAllText(path,
						  """
						  <?xml version="1.0" encoding="utf-8"?>
						  <package>
						  	<metadata>
						  		<id>Monaco.Template</id>
						  		<version>2.8.0</version>
						  	</metadata>
						  </package>
						  """);
		return path;
	}

	private static string Job(string yaml, string id)
	{
		var marker = "\n  " + id + ":";
		var start = yaml.IndexOf(marker, StringComparison.Ordinal);
		start.Should().BeGreaterThanOrEqualTo(0);
		var next = yaml.IndexOf("\n  published:", start + marker.Length, StringComparison.Ordinal);
		return next < 0 ? yaml[start..] : yaml[start..next];
	}

	private static List<string> StepNames(string job)
	{
		var names = new List<string>();
		const string marker = "- name: ";
		var index = 0;
		while ((index = job.IndexOf(marker, index, StringComparison.Ordinal)) >= 0)
		{
			var end = job.IndexOf('\n', index);
			names.Add(job[(index + marker.Length)..end].Trim());
			index = end;
		}

		return names;
	}

	private static int IndexOf(List<string> names, string name)
	{
		var index = names.IndexOf(name);
		index.Should().BeGreaterThanOrEqualTo(0);
		return index;
	}

	private static string Temp()
	{
		var path = Path.Combine(Path.GetTempPath(), "monaco-rc-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(path);
		return path;
	}

	private static string FindRepoFile(string relative)
	{
		foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
		{
			for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
			{
				var candidate = Path.Combine(directory.FullName, relative);
				if (File.Exists(candidate))
					return candidate;
			}
		}

		throw new FileNotFoundException(relative);
	}

	private readonly record struct Ready(byte[] Manifest, string Assets, string Tag, string Run, string Tier3, string FileName, string Hash);

	private static Ready ReadyRelease(string root, string tier3Id = "1234567890", int tier3Attempt = 1)
	{
		var directory = Path.Combine(root, "pkg");
		WritePackage(directory, "Monaco.Template." + Version + ".nupkg", Version);
		ReleaseCandidateEngine.TryAcceptPackageDirectory(directory, ReleaseCandidateEngine.PackageId, Version, out var acceptance, out var error).Should().BeTrue(error);
		var manifest = new ReleaseManifest(1,
										   Sha,
										   ReleaseCandidateEngine.PackageId,
										   Version,
										   acceptance.FileName,
										   acceptance.Sha256,
										   "1234567890",
										   1,
										   tier3Id,
										   tier3Attempt);
		ReleaseCandidateEngine.TryWriteManifest(manifest, out var bytes, out error).Should().BeTrue(error);
		return new(bytes,
				   ReleaseCandidateEngine.ManifestFileName + "\n" + acceptance.FileName + "\n",
				   TagText(),
				   RunText("1234567890", 1, acceptance.Sha256),
				   RunText(tier3Id, tier3Attempt, acceptance.Sha256),
				   acceptance.FileName,
				   acceptance.Sha256);
	}

	private static string Decide(string root,
								 Ready ready,
								 string nuget,
								 string phase,
								 int attempt,
								 string? assets = null,
								 string? tag = null,
								 string? run = null,
								 string? tier3 = null,
								 byte[]? manifest = null,
								 string? uploaded = null,
								 string? served = null) =>
		ReleaseCandidateEngine.DecidePublication(manifest ?? ready.Manifest,
												 Path.Combine(root, "pkg"),
												 assets ?? ready.Assets,
												 tag ?? ready.Tag,
												 run ?? ready.Run,
												 tier3 ?? ready.Tier3,
												 nuget,
												 phase,
												 attempt,
												 uploaded,
												 served);

	private static void RejectPublication(string root, Ready ready, byte[] manifest) =>
		Decide(root, ready, NugetText(404), ReleaseCandidateEngine.PublicationPhaseBefore, 1, manifest: manifest)
			.Should().Be(ReleaseCandidateEngine.DecisionReject);

	private static byte[] Written(string version)
	{
		var manifest = new ReleaseManifest(1,
										   Sha,
										   ReleaseCandidateEngine.PackageId,
										   version,
										   "Monaco.Template." + version + ".nupkg",
										   Hash,
										   "1234567890",
										   1,
										   "1234567890",
										   1);
		ReleaseCandidateEngine.TryWriteManifest(manifest, out var bytes, out var error).Should().BeTrue(error);
		return bytes;
	}

	private static string RunText(string runId,
								  int attempt,
								  string hash,
								  string workflow = ".github/workflows/release.yml",
								  string ev = "workflow_dispatch",
								  string conclusion = "success",
								  string sha = Sha,
								  int toolExit = 0) =>
		"tool-exit: " + toolExit + "\n" +
		"run-id: " + runId + "\n" +
		"run-attempt: " + attempt + "\n" +
		"workflow: " + workflow + "\n" +
		"event: " + ev + "\n" +
		"conclusion: " + conclusion + "\n" +
		"head-sha: " + sha + "\n" +
		"recorded-package-id: " + ReleaseCandidateEngine.PackageId + "\n" +
		"recorded-package-version: " + Version + "\n" +
		"recorded-nupkg-sha256: " + hash + "\n";

	private static string TagText(string name = "v" + Version, string objectType = "commit", string sha = Sha, int toolExit = 0) =>
		"tool-exit: " + toolExit + "\nname: " + name + "\nobject-type: " + objectType + "\nsha: " + sha + "\n";

	private static string NugetText(int? status, int toolExit = 0) =>
		toolExit != 0 || status is null
			? "tool-exit: " + toolExit + "\nhttp-status:\n"
			: "tool-exit: 0\nhttp-status: " + status.Value + "\n";

	private static int PublishCommand(string root, Ready ready, string nuget, string phase, int attempt, string? uploaded = null, string? served = null) =>
		ReleaseCandidateRun.Execute(PublishArguments(root, ready, nuget, phase, attempt, uploaded, served));

	private static Task<(int ExitCode, string Stdout, string Stderr)> HarnessPublish(string root, Ready ready, string nuget, string phase, int attempt, string? uploaded = null, string? served = null) =>
		RunHarnessAsync(PublishArguments(root, ready, nuget, phase, attempt, uploaded, served));

	private static string[] PublishArguments(string root, Ready ready, string nuget, string phase, int attempt, string? uploaded, string? served)
	{
		var manifest = Path.Combine(root, "manifest.json");
		var assets = Path.Combine(root, "assets.txt");
		var tag = Path.Combine(root, "tag.txt");
		var run = Path.Combine(root, "run.txt");
		var tier3 = Path.Combine(root, "tier3.txt");
		var nugetPath = Path.Combine(root, "nuget.txt");
		File.WriteAllBytes(manifest, ready.Manifest);
		File.WriteAllText(assets, ready.Assets);
		File.WriteAllText(tag, ready.Tag);
		File.WriteAllText(run, ready.Run);
		File.WriteAllText(tier3, ready.Tier3);
		File.WriteAllText(nugetPath, nuget);
		var args = new List<string>
		{
			"publish",
			"--manifest", manifest,
			"--directory", Path.Combine(root, "pkg"),
			"--assets", assets,
			"--tag-probe", tag,
			"--run-probe", run,
			"--tier3-probe", tier3,
			"--nuget-probe", nugetPath,
			"--phase", phase,
			"--attempt", attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)
		};
		if (uploaded is not null)
		{
			args.Add("--content-hash");
			args.Add(uploaded);
		}

		if (served is not null)
		{
			args.Add("--served-content-hash");
			args.Add(served);
		}

		return [.. args];
	}

	private static async Task<(int ExitCode, string Stdout, string Stderr)> RunHarnessAsync(params string[] args)
	{
		var csproj = FindRepoFile(Path.Combine("eng", "Monaco.Eng.SameBitPublish", "Monaco.Eng.SameBitPublish.csproj"));
		var start = new ProcessStartInfo("dotnet")
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};
		start.Environment["DOTNET_NOLOGO"] = "1";
		start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
		start.Environment["NUGET_CERT_REVOCATION_MODE"] = "offline";
		start.ArgumentList.Add("run");
		start.ArgumentList.Add("--project");
		start.ArgumentList.Add(csproj);
		start.ArgumentList.Add("--");
		foreach (var arg in args)
			start.ArgumentList.Add(arg);

		using var process = Process.Start(start);
		process.Should().NotBeNull();
		var stdoutTask = process!.StandardOutput.ReadToEndAsync();
		var stderrTask = process.StandardError.ReadToEndAsync();
		using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
		try
		{
			await process.WaitForExitAsync(timeout.Token);
		}
		catch (OperationCanceledException)
		{
			process.Kill(entireProcessTree: true);
			throw new TimeoutException(await stderrTask);
		}

		return (process.ExitCode, await stdoutTask, await stderrTask);
	}

	private static string LastLine(string text)
	{
		var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
		return lines.Length == 0 ? "" : lines[^1].Trim();
	}

	private static void WriteSignablePackage(string path, string contentText = "same-bit")
	{
		var builder = new PackageBuilder
		{
			Id = ReleaseCandidateEngine.PackageId,
			Version = NuGetVersion.Parse(Version),
			Description = "Same-bit content hash fixture."
		};
		builder.Authors.Add("Monaco");
		var content = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".readme.txt");
		File.WriteAllText(content, contentText);
		builder.Files.Add(new PhysicalPackageFile { SourcePath = content, TargetPath = "readme.txt" });
		using var stream = File.Create(path);
		builder.Save(stream);
	}

	private static async Task SignCopyAsync(string source, string destination)
	{
		Environment.SetEnvironmentVariable("NUGET_CERT_REVOCATION_MODE", "offline");
		using var rsa = RSA.Create(2048);
		var certificateRequest = new CertificateRequest(new X500DistinguishedName("CN=Monaco Other Signature"),
														rsa,
														System.Security.Cryptography.HashAlgorithmName.SHA256,
														RSASignaturePadding.Pkcs1);
		certificateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
		certificateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
		var usages = new OidCollection { new Oid("1.3.6.1.5.5.7.3.3") };
		certificateRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, true));
		using var generated = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
		using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx, "monaco"), "monaco", X509KeyStorageFlags.Exportable);
		using var signRequest = new AuthorSignPackageRequest(certificate, NuGet.Common.HashAlgorithmName.SHA256);
		signRequest.AllowUntrustedRoot = true;
		var partial = destination + ".partial";
		using (var options = SigningOptions.CreateFromFilePaths(source, partial, false, new X509SignatureProvider(null), NullLogger.Instance))
			await SigningUtility.SignAsync(options, signRequest, CancellationToken.None);

		File.Move(partial, destination, overwrite: true);
	}
}
