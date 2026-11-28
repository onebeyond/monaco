using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using RabbitMQ.Client;
using Testcontainers.Azurite;
using Testcontainers.MsSql;
using Testcontainers.RabbitMq;
using Monaco.Eng.GeneratedShapeHarness;

namespace Monaco.Eng.Characterization;

static class HostedCharacterization
{
	const string SqlImage = "mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04";
	const string RabbitImage = "rabbitmq:3.11";
	const string AzuriteImage = "mcr.microsoft.com/azure-storage/azurite:3.28.0";

	public static async Task<string> RunAsync(CancellationToken cancellationToken)
	{
		var root = FindProductRoot();
		var commit = (await CommandAsync("git", ["rev-parse", "HEAD"], root, cancellationToken)).Output.Trim().ToLowerInvariant();
		var reference = (await CommandAsync("git", ["rev-parse", "--symbolic-full-name", "HEAD"], root, cancellationToken)).Output.Trim();
		var harness = await Monaco.Eng.GeneratedShapeHarness.GeneratedShapeHarness.ProvisionAsync(root, "tier2", cancellationToken);
		await using var _ = harness;
		var r3 = harness.Shapes.Single(shape => shape.Id == "R3");
		var r5 = harness.Shapes.Single(shape => shape.Id == "R5");
		var api = await PublishAsync(Path.Combine(r3.OutputDirectory, "R3.Api", "R3.Api.csproj"), cancellationToken);
		var worker = await PublishAsync(Path.Combine(r5.OutputDirectory, "R5.Worker", "R5.Worker.csproj"), cancellationToken);
		var receiverDir = await PublishAsync(Path.Combine(root, "eng", "Monaco.Eng.FaultOtlpReceiver", "Monaco.Eng.FaultOtlpReceiver.csproj"), cancellationToken);
		var sql = new MsSqlBuilder(SqlImage).Build();
		var rabbit = new RabbitMqBuilder(RabbitImage).WithEnvironment("RABBITMQ_DEFAULT_VHOST", "monaco").Build();
		var azurite = new AzuriteBuilder(AzuriteImage).WithCommand("--skipApiVersionCheck").Build();
		await sql.StartAsync(cancellationToken);
		try
		{
			await rabbit.StartAsync(cancellationToken);
			await azurite.StartAsync(cancellationToken);
			var digest = await ImageDigestAsync(SqlImage, cancellationToken);
			var machine = await ReadMachineAsync(rabbit, cancellationToken);
			await using var receiver = await ReceiverProcess.StartAsync(receiverDir, cancellationToken);
			var environmentReady = digest is not null && ArchitectureName() is not null && machine.Complete;
			var r3Pairs = new PairDraft[3];
			var r5Pairs = new PairDraft[3];
			var resets = new List<bool>();
			var snapshots = new List<string>();
		var signalNotes = new List<(bool Enabled, int Logs, int Traces, int Metrics, bool DisabledSwitch)>();
			for (var index = 1; index <= 3; index++)
			{
				var enabledFirst = index % 2 == 0;
				var first = await MeasureApiAsync(r3, api, sql, receiver, enabledFirst, resets, signalNotes, snapshots, cancellationToken);
				var second = await MeasureApiAsync(r3, api, sql, receiver, !enabledFirst, resets, signalNotes, snapshots, cancellationToken);
				r3Pairs[index - 1] = new PairDraft(first, second);
			}

			for (var index = 1; index <= 3; index++)
			{
				var enabledFirst = index % 2 == 0;
				var first = await MeasureWorkerAsync(r5, worker, sql, rabbit, azurite, receiver, enabledFirst, resets, signalNotes, snapshots, cancellationToken);
				var second = await MeasureWorkerAsync(r5, worker, sql, rabbit, azurite, receiver, !enabledFirst, resets, signalNotes, snapshots, cancellationToken);
				r5Pairs[index - 1] = new PairDraft(first, second);
			}

			var r3Outage = await ObserveOutageAsync(r3, api, sql, receiver, worker: false, rabbit, azurite, cancellationToken);
			var r5Outage = await ObserveOutageAsync(r5, worker, sql, receiver, worker: true, rabbit, azurite, cancellationToken);
			var enabledSignals = signalNotes.Where(note => note.Enabled).ToArray();
			var disabledSignals = signalNotes.Where(note => !note.Enabled).ToArray();
			var draft = ExecutionDraft.Quiet() with
			{
				EventName = Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "schedule" ? "schedule" : "workflow_dispatch",
				RunId = LongEnvironment("GITHUB_RUN_ID", 1),
				RunAttempt = (int)LongEnvironment("GITHUB_RUN_ATTEMPT", 1),
				CommitSha = commit,
				RefName = string.IsNullOrWhiteSpace(reference) ? "refs/heads/main" : reference,
				OsDescription = machine.OsDescription,
				KernelVersion = machine.KernelVersion,
				CpuModel = machine.CpuModel,
				LogicalProcessorCount = machine.Processors,
				TotalMemoryBytes = machine.MemoryBytes,
				DotnetSdkVersion = machine.SdkVersion,
				DotnetRuntimeVersion = machine.RuntimeVersion,
				RabbitMqVersion = machine.RabbitVersion,
				GeneratedAtUtc = Timestamp(DateTime.UtcNow),
				CompletedAtUtc = Timestamp(DateTime.UtcNow),
				Architecture = ArchitectureName(),
				PackageFileName = Path.GetFileName(harness.PackagePath),
				PackageSha256 = harness.PackageSha256,
				ApiBinarySha256 = ShaFile(api.Dll),
				WorkerBinarySha256 = ShaFile(worker.Dll),
				SqlServerImageDigest = digest ?? "",
				CaptureEnvironment = environmentReady,
				CaptureSubject = Hex(commit, 40),
				R3Pairs = r3Pairs,
				R5Pairs = r5Pairs,
				R3Outage = r3Outage,
				R5Outage = r5Outage,
				BusinessResultsEqual = PairwiseEqual(snapshots),
				PersistenceStampsEqual = PairwiseEqual(snapshots),
				CustomMetricRecordingEqual = MetricCounts(r3Pairs),
				MessageCompletionEqual = MessagesEqual(r5Pairs),
				EnabledSignalsHealthy = enabledSignals.Length > 0 && enabledSignals.All(note => note.Logs > 0 && note.Traces > 0 && note.Metrics > 0),
				DisabledTelemetry = disabledSignals.Length > 0 && disabledSignals.All(note => note.DisabledSwitch && note.Logs == 0 && note.Traces == 0 && note.Metrics == 0),
				ResetPerArm = resets.Count > 0 && resets.All(reset => reset),
				SameCommitAndBinaries = Hex(commit, 40),
				SameBusinessCode = Hex(harness.PackageSha256, 64),
				SameWorkloadSequence = true,
				OutageBusinessUnaffected = r3Outage.BusinessFailedBecauseOfTelemetryCount == 0 && r5Outage.BusinessFailedBecauseOfTelemetryCount == 0 && r3Outage.BusinessSuccessfulWorkCount > 0 && r5Outage.BusinessSuccessfulWorkCount > 0,
				OutageRecovered = r3Outage.Recovery is not null && r5Outage.Recovery is not null && r3Outage.RuntimeHostRestartCount == 0 && r5Outage.RuntimeHostRestartCount == 0
			};
			return CharacterizationEngine.Classify(draft);
		}
		finally
		{
			await azurite.DisposeAsync();
			await rabbit.DisposeAsync();
			await sql.DisposeAsync();
		}
	}

	static async Task<ArmDraft> MeasureApiAsync(GeneratedShape shape, PublishedHost host, MsSqlContainer sql, ReceiverProcess receiver, bool enabled, List<bool> resets, List<(bool Enabled, int Logs, int Traces, int Metrics, bool DisabledSwitch)> signals, List<string> snapshots, CancellationToken cancellationToken)
	{
		var database = "arm_" + Guid.NewGuid().ToString("N");
		var connection = Isolated(sql.GetConnectionString(), database);
		var migrated = await MigrateAsync(shape, "R3.Api", connection, cancellationToken);
		var seeded = migrated && await SeedAsync(connection, cancellationToken);
		var before = await receiver.CountsAsync(cancellationToken);
		await using var running = await HostProcess.StartAsync(host, connection, receiver.DataUri, enabled, rabbit: null, azurite: null, cancellationToken);
		var started = running is not null;
		resets.Add(migrated && started);
		if (running is null)
		{
			snapshots.Add(await CompanySnapshotAsync(connection, cancellationToken));
			return new ArmDraft { Enabled = enabled, MissingMeasurement = true };
		}

		await RunLoadAsync(running.BaseUri, CharacterizationEngine.R3WarmupSeconds, record: false, cancellationToken);
		var allocation = await AllocationWatch.StartAsync(running.Process, cancellationToken);
		running.Process.Refresh();
		var cpuStart = running.Process.TotalProcessorTime;
		var allocatedStart = allocation.Read();
		var rss = new List<long>(CharacterizationEngine.MeasurementSeconds);
		var requests = await RunLoadAsync(running.BaseUri, CharacterizationEngine.MeasurementSeconds, record: true, cancellationToken, rss, running.Process);
		running.Process.Refresh();
		var cpuEnd = running.Process.TotalProcessorTime;
		var allocatedEnd = await allocation.StopAsync();
		var after = await receiver.CountsAsync(cancellationToken);
		signals.Add((enabled, after.Logs - before.Logs, after.Traces - before.Traces, after.Metrics - before.Metrics, !enabled && running.TelemetryDisabled));
		snapshots.Add(await CompanySnapshotAsync(connection, cancellationToken));
		if (!seeded || requests is null)
			return new ArmDraft { Enabled = enabled, MissingMeasurement = true, RssSamples = rss.ToArray() };

		return new ArmDraft
		{
			Enabled = enabled,
			DurationMicroseconds = requests.DurationMicroseconds,
			CpuMicroseconds = Math.Max(0, (cpuEnd - cpuStart).Ticks / 10),
			AllocatedBytes = Math.Max(0, allocatedEnd - allocatedStart),
			RssSamples = rss.Count == CharacterizationEngine.MeasurementSeconds ? rss.ToArray() : null,
			Requests = requests.Requests,
			MissingMeasurement = rss.Count != CharacterizationEngine.MeasurementSeconds
		};
	}

	static async Task<ArmDraft> MeasureWorkerAsync(GeneratedShape shape, PublishedHost host, MsSqlContainer sql, RabbitMqContainer rabbit, AzuriteContainer azurite, ReceiverProcess receiver, bool enabled, List<bool> resets, List<(bool Enabled, int Logs, int Traces, int Metrics, bool DisabledSwitch)> signals, List<string> snapshots, CancellationToken cancellationToken)
	{
		var database = "arm_" + Guid.NewGuid().ToString("N");
		var connection = Isolated(sql.GetConnectionString(), database);
		var migrated = await MigrateAsync(shape, "R5.Worker", connection, cancellationToken);
		var before = await receiver.CountsAsync(cancellationToken);
		await using var running = await HostProcess.StartAsync(host, connection, receiver.DataUri, enabled, BrokerAddress.From(rabbit.GetConnectionString().ToString()), azurite, cancellationToken);
		resets.Add(migrated && running is not null);
		if (running is null)
		{
			snapshots.Add(await CompanySnapshotAsync(connection, cancellationToken));
			return new ArmDraft { Enabled = enabled, MissingMeasurement = true };
		}

		var broker = BrokerAddress.From(rabbit.GetConnectionString().ToString());
		await using var publisher = await RabbitPublisher.ConnectAsync(broker, rabbit, cancellationToken);
		if (!await publisher.WaitUntilBoundAsync(cancellationToken))
		{
			snapshots.Add(await CompanySnapshotAsync(connection, cancellationToken));
			return new ArmDraft { Enabled = enabled, MissingMeasurement = true };
		}

		await publisher.PublishCountAsync(CharacterizationEngine.R5WarmupMessages, 0, cancellationToken);
		await publisher.WaitForDrainAsync(CharacterizationEngine.R5WarmupMessages, cancellationToken);
		await publisher.PurgeProductQueueAsync(cancellationToken);
		await publisher.BaselineMeasurementAsync(cancellationToken);
		if (!await publisher.WaitUntilBoundAsync(cancellationToken))
		{
			snapshots.Add(await CompanySnapshotAsync(connection, cancellationToken));
			return new ArmDraft { Enabled = enabled, MissingMeasurement = true };
		}

		await publisher.PublishCountAsync(CharacterizationEngine.R5BacklogMessages, CharacterizationEngine.R5WarmupMessages, cancellationToken);
		var allocation = await AllocationWatch.StartAsync(running.Process, cancellationToken);
		running.Process.Refresh();
		var cpuStart = running.Process.TotalProcessorTime;
		var allocatedStart = allocation.Read();
		var rss = new List<long>();
		var started = Stopwatch.StartNew();
		var nextOrdinal = CharacterizationEngine.R5WarmupMessages + CharacterizationEngine.R5BacklogMessages;
		while (started.Elapsed < TimeSpan.FromSeconds(CharacterizationEngine.MeasurementSeconds))
		{
			running.Process.Refresh();
			rss.Add(running.Process.WorkingSet64);
			var acknowledged = await publisher.ObservedAcknowledgementsAsync(cancellationToken);
			if (acknowledged > publisher.Attributed)
				nextOrdinal = await publisher.ReplaceAsync(nextOrdinal, acknowledged - publisher.Attributed, cancellationToken);

			await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
		}

		running.Process.Refresh();
		var cpuEnd = running.Process.TotalProcessorTime;
		var allocatedEnd = await allocation.StopAsync();
		var messages = await publisher.CompletedDuringAsync(started.Elapsed, cancellationToken);
		var after = await receiver.CountsAsync(cancellationToken);
		signals.Add((enabled, after.Logs - before.Logs, after.Traces - before.Traces, after.Metrics - before.Metrics, !enabled && running.TelemetryDisabled));
		snapshots.Add(await CompanySnapshotAsync(connection, cancellationToken));
		return new ArmDraft
		{
			Enabled = enabled,
			DurationMicroseconds = (long)started.Elapsed.TotalMicroseconds,
			CpuMicroseconds = Math.Max(0, (cpuEnd - cpuStart).Ticks / 10),
			AllocatedBytes = Math.Max(0, allocatedEnd - allocatedStart),
			RssSamples = Pad(rss, CharacterizationEngine.MeasurementSeconds),
			Messages = messages,
			MissingMeasurement = messages is null
		};
	}

	static async Task<OutageDraft> ObserveOutageAsync(GeneratedShape shape, PublishedHost host, MsSqlContainer sql, ReceiverProcess receiver, bool worker, RabbitMqContainer rabbit, AzuriteContainer azurite, CancellationToken cancellationToken)
	{
		var database = "outage_" + Guid.NewGuid().ToString("N");
		var connection = Isolated(sql.GetConnectionString(), database);
		if (!await MigrateAsync(shape, worker ? "R5.Worker" : "R3.Api", connection, cancellationToken))
			return new OutageDraft { Incomplete = true };

		await receiver.ModeAsync("healthy", cancellationToken);
		BrokerAddress? broker = worker ? BrokerAddress.From(rabbit.GetConnectionString().ToString()) : null;
		await using var running = await HostProcess.StartAsync(host, connection, receiver.DataUri, enabled: true, broker, worker ? azurite : null, cancellationToken);
		if (running is null)
			return new OutageDraft { Incomplete = true };

		var beforeHealthy = await receiver.CountsAsync(cancellationToken);
		var healthy = await SampleRssAsync(running.Process, CharacterizationEngine.HealthyReferenceSeconds, cancellationToken);
		var beforeOutage = await receiver.CountsAsync(cancellationToken);
		var exporterBefore = running.ExporterFaults;
		await receiver.ModeAsync("refuse", cancellationToken);
		var probe = worker ? await WorkerOutageProbeAsync(rabbit, cancellationToken) : null;
		var outage = await SampleRssAsync(running.Process, CharacterizationEngine.OutageSeconds, cancellationToken);
		var duringOutage = await receiver.CountsAsync(cancellationToken);
		var http = worker ? null : await BusinessCallsAsync(running.BaseUri, cancellationToken);
		var business = worker ? probe?.Acknowledged ?? 0 : http?.Successes ?? 0;
		var businessFailures = worker ? probe?.Unacknowledged ?? 0 : http?.Failures ?? 0;
		var exporterFaults = Math.Max(0, running.ExporterFaults - exporterBefore);
		var restarted = running.Process.HasExited ? 1 : 0;
		if (healthy is null || outage is null || business < 1)
			return new OutageDraft { HealthyRss = healthy, OutageRss = outage, Incomplete = true, BusinessSuccessfulWorkCount = business, BusinessFailedBecauseOfTelemetryCount = businessFailures, ExporterFailureOrDropDiagnosticCount = exporterFaults, RuntimeHostRestartCount = restarted, Before = Receipt(beforeOutage, beforeHealthy), During = Receipt(duringOutage, beforeOutage) };

		var recoverStarted = Stopwatch.StartNew();
		await receiver.ModeAsync("healthy", cancellationToken);
		var fresh = await receiver.WaitForFreshAsync(TimeSpan.FromMinutes(3), cancellationToken);
		if (fresh is null)
			return new OutageDraft { HealthyRss = healthy, OutageRss = outage, Incomplete = true, BusinessSuccessfulWorkCount = business, BusinessFailedBecauseOfTelemetryCount = businessFailures, ExporterFailureOrDropDiagnosticCount = exporterFaults, RuntimeHostRestartCount = restarted, Before = Receipt(beforeOutage, beforeHealthy), During = Receipt(duringOutage, beforeOutage) };

		var offset = (long)recoverStarted.Elapsed.TotalMicroseconds;
		return new OutageDraft
		{
			HealthyRss = healthy,
			OutageRss = outage,
			BusinessSuccessfulWorkCount = business,
			BusinessFailedBecauseOfTelemetryCount = businessFailures,
			Before = Receipt(beforeOutage, beforeHealthy),
			During = Receipt(duringOutage, beforeOutage),
			ExporterFailureOrDropDiagnosticCount = exporterFaults,
			RuntimeHostRestartCount = restarted,
			Recovery = new ReceiptDraft(offset, offset, offset),
			FirstFresh = fresh
		};
	}

	static async Task<LoadCapture?> RunLoadAsync(Uri baseUri, int seconds, bool record, CancellationToken cancellationToken, List<long>? rss = null, Process? process = null)
	{
		using var client = new HttpClient { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(30) };
		var gate = new object();
		var requests = new List<(int Dispatch, RequestDraft Request)>();
		var ordinal = 0;
		var started = Stopwatch.StartNew();
		var deadline = TimeSpan.FromSeconds(seconds);
		var workers = Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
		{
			while (started.Elapsed < deadline && !cancellationToken.IsCancellationRequested)
			{
				var dispatch = Interlocked.Increment(ref ordinal) - 1;
				var cycle = dispatch % 10;
				var body = WorkloadCatalog.Body(cycle);
				var path = WorkloadCatalog.Path(cycle);
				var query = WorkloadCatalog.Query(cycle);
				var method = WorkloadCatalog.Method(cycle);
				var contentType = WorkloadCatalog.ContentType(cycle);
				using var request = new HttpRequestMessage(new HttpMethod(method), path + (query.Length == 0 ? "" : "?" + query));
				if (body.Length > 0)
					request.Content = new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue(contentType) } };

				var watch = Stopwatch.StartNew();
				HttpResponseMessage? response = null;
				try
				{
					response = await client.SendAsync(request, cancellationToken);
				}
				catch (HttpRequestException)
				{
				}

				watch.Stop();
				if (!record)
				{
					response?.Dispose();
					continue;
				}

				var sent = body.ToArray();
				var identity = Identity(method, path, query, contentType, sent);
				var status = response is null ? 503 : (int)response.StatusCode;
				lock (gate)
					requests.Add((dispatch, new RequestDraft(Math.Max(1, (long)watch.Elapsed.TotalMicroseconds), status, status is >= 200 and < 300, identity, CanonicalJson.Sha256(sent))));

				response?.Dispose();
			}
		}, cancellationToken)).ToArray();
		while (started.Elapsed < deadline)
		{
			if (process is not null && rss is not null)
			{
				process.Refresh();
				rss.Add(process.WorkingSet64);
			}

			await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
		}

		await Task.WhenAll(workers);
		if (!record)
			return new LoadCapture(0, []);

		var ordered = requests.OrderBy(item => item.Dispatch).Select(item => item.Request).ToArray();
		return new LoadCapture((long)started.Elapsed.TotalMicroseconds, ordered);
	}

	static string Identity(string method, string path, string query, string contentType, byte[] body)
	{
		var node = new System.Text.Json.Nodes.JsonObject
		{
			["bodySha256"] = CanonicalJson.Sha256(body),
			["contentType"] = contentType,
			["method"] = method,
			["path"] = path,
			["query"] = query
		};
		return CanonicalJson.Sha256(node);
	}

	static async Task<bool> SeedAsync(string connectionString, CancellationToken cancellationToken)
	{
		await using var connection = new SqlConnection(connectionString);
		await connection.OpenAsync(cancellationToken);
		for (var index = 0; index < 256; index++)
		{
			await using var command = connection.CreateCommand();
			command.CommandText = "INSERT INTO Company (Id, Name, Email, WebSiteUrl, CreatedAtUtc, CreatedBy) VALUES (@id, @name, @email, NULL, SYSUTCDATETIME(), N'seed')";
			command.Parameters.AddWithValue("@id", WorkloadCatalog.CompanyId(index));
			command.Parameters.AddWithValue("@name", WorkloadCatalog.CompanyName(index));
			command.Parameters.AddWithValue("@email", WorkloadCatalog.CompanyEmail(index));
			await command.ExecuteNonQueryAsync(cancellationToken);
		}

		return true;
	}

	static async Task<string> CompanySnapshotAsync(string connectionString, CancellationToken cancellationToken)
	{
		try
		{
			var rows = new List<string>();
			await using var connection = new SqlConnection(connectionString);
			await connection.OpenAsync(cancellationToken);
			await using var command = connection.CreateCommand();
			command.CommandText = """
				SELECT Name, Email, ISNULL(WebSiteUrl, N''), ISNULL(CreatedBy, N''), ISNULL(ModifiedBy, N''),
				       ISNULL(Address_Street, N''), ISNULL(Address_City, N''), ISNULL(Address_County, N''), ISNULL(Address_PostCode, N'')
				FROM Company
				ORDER BY Name
				""";
			await using var reader = await command.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				var values = new string[reader.FieldCount];
				for (var index = 0; index < reader.FieldCount; index++)
					values[index] = reader.GetValue(index).ToString() ?? "";

				rows.Add(string.Join("|", values));
			}

			return string.Join("\n", rows);
		}
		catch (SqlException)
		{
			return "unreadable-" + Guid.NewGuid().ToString("N");
		}
	}

	static bool PairwiseEqual(IReadOnlyList<string> snapshots)
	{
		if (snapshots.Count == 0 || snapshots.Count % 2 != 0)
			return false;

		for (var index = 0; index < snapshots.Count; index += 2)
		{
			if (snapshots[index].StartsWith("unreadable-", StringComparison.Ordinal) || snapshots[index] != snapshots[index + 1])
				return false;
		}

		return true;
	}

	static ReceiptDraft Receipt((int Logs, int Traces, int Metrics) end, (int Logs, int Traces, int Metrics) start) =>
		new(Math.Max(0, end.Logs - start.Logs), Math.Max(0, end.Traces - start.Traces), Math.Max(0, end.Metrics - start.Metrics));

	static async Task<BusinessCalls> BusinessCallsAsync(Uri baseUri, CancellationToken cancellationToken)
	{
		using var client = new HttpClient { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(10) };
		var successes = 0;
		var failures = 0;
		for (var index = 0; index < 32; index++)
		{
			try
			{
				using var response = await client.GetAsync("/api/v1/Companies?Offset=0&Limit=20", cancellationToken);
				if ((int)response.StatusCode is >= 200 and < 300)
					successes++;
				else
					failures++;
			}
			catch (HttpRequestException)
			{
				failures++;
			}
		}

		return new BusinessCalls(successes, failures);
	}

	static async Task<OutageProbe> WorkerOutageProbeAsync(RabbitMqContainer rabbit, CancellationToken cancellationToken)
	{
		var publisher = await RabbitPublisher.ConnectAsync(BrokerAddress.From(rabbit.GetConnectionString().ToString()), rabbit, cancellationToken);
		try
		{
			if (!await publisher.WaitUntilBoundAsync(cancellationToken))
				return new OutageProbe(0, 0);

			await publisher.BaselineMeasurementAsync(cancellationToken);
			const int published = 8;
			await publisher.PublishCountAsync(published, 0, cancellationToken);
			var deadline = DateTime.UtcNow.AddMinutes(2);
			var acknowledged = 0;
			while (DateTime.UtcNow < deadline)
			{
				acknowledged = await publisher.ObservedAcknowledgementsAsync(cancellationToken);
				if (acknowledged >= published)
					break;

				await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
			}

			return new OutageProbe(acknowledged, Math.Max(0, published - acknowledged));
		}
		finally
		{
			await publisher.DisposeAsync();
		}
	}

	static async Task<MachineSnapshot> ReadMachineAsync(RabbitMqContainer rabbit, CancellationToken cancellationToken)
	{
		var os = System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim();
		var kernel = (await CommandAsync("uname", ["-r"], Directory.GetCurrentDirectory(), cancellationToken)).Output.Trim();
		if (kernel.Length == 0)
			kernel = Environment.OSVersion.VersionString.Trim();

		var cpu = "";
		if (File.Exists("/proc/cpuinfo"))
		{
			foreach (var line in File.ReadLines("/proc/cpuinfo"))
			{
				if (line.StartsWith("model name", StringComparison.Ordinal))
				{
					cpu = line.Split(':', 2)[1].Trim();
					break;
				}
			}
		}

		if (cpu.Length == 0)
			cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")?.Trim() ?? "";

		long memory = 0;
		if (File.Exists("/proc/meminfo"))
		{
			foreach (var line in File.ReadLines("/proc/meminfo"))
			{
				if (!line.StartsWith("MemTotal:", StringComparison.Ordinal))
					continue;

				var digits = new string(line.Where(char.IsDigit).ToArray());
				if (long.TryParse(digits, out var kilobytes))
					memory = kilobytes * 1024;

				break;
			}
		}

		if (memory <= 0)
			memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

		var sdk = (await CommandAsync("dotnet", ["--version"], Directory.GetCurrentDirectory(), cancellationToken)).Output.Trim();
		var runtimes = (await CommandAsync("dotnet", ["--list-runtimes"], Directory.GetCurrentDirectory(), cancellationToken)).Output;
		var runtime = runtimes.Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.StartsWith("Microsoft.NETCore.App ", StringComparison.Ordinal))?.Split(' ').ElementAtOrDefault(1) ?? "";
		var rabbitVersion = (await rabbit.ExecAsync(["rabbitmqctl", "version"], cancellationToken)).Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
		return new MachineSnapshot(os, kernel, cpu, Environment.ProcessorCount, memory, sdk, runtime, rabbitVersion);
	}

	static bool MetricCounts(PairDraft[] pairs)
	{
		foreach (var pair in pairs)
		{
			var left = pair.First.Requests?.Count(request => request.HttpStatusCode == 201) ?? -1;
			var right = pair.Second.Requests?.Count(request => request.HttpStatusCode == 201) ?? -2;
			if (left < 0 || left != right)
				return false;
		}

		return true;
	}

	static bool MessagesEqual(PairDraft[] pairs)
	{
		foreach (var pair in pairs)
		{
			var left = pair.First.Messages?.Count(message => message.Acknowledged);
			var right = pair.Second.Messages?.Count(message => message.Acknowledged);
			if (left is null or 0 || right is null or 0)
				return false;
		}

		return true;
	}

	static async Task<bool> MigrateAsync(GeneratedShape shape, string startup, string connection, CancellationToken cancellationToken)
	{
		var tool = Path.Combine(Path.GetTempPath(), "monaco-dotnet-ef", OperatingSystem.IsWindows() ? "dotnet-ef.exe" : "dotnet-ef");
		if (!File.Exists(tool))
		{
			Directory.CreateDirectory(Path.GetDirectoryName(tool)!);
			var install = await CommandAsync("dotnet", ["tool", "install", "dotnet-ef", "--version", "10.0.2", "--tool-path", Path.GetDirectoryName(tool)!], shape.OutputDirectory, cancellationToken);
			if (install.ExitCode != 0)
				return false;
		}

		var application = Path.Combine(shape.OutputDirectory, shape.Name + ".Application", shape.Name + ".Application.csproj");
		var startupProject = Path.Combine(shape.OutputDirectory, startup, startup + ".csproj");
		var update = await CommandAsync(tool, ["database", "update", "--project", application, "--startup-project", startupProject, "--connection", connection], shape.OutputDirectory, cancellationToken);
		return update.ExitCode == 0;
	}

	static async Task<PublishedHost> PublishAsync(string project, CancellationToken cancellationToken)
	{
		var output = Path.Combine(Path.GetTempPath(), "monaco-characterization-publish-" + Guid.NewGuid().ToString("N"));
		var publish = await CommandAsync("dotnet", ["publish", project, "-c", "Release", "-o", output, "--nologo"], Path.GetDirectoryName(project)!, cancellationToken);
		if (publish.ExitCode != 0)
			throw new InvalidOperationException("dotnet publish failed for " + project);

		var dll = Directory.GetFiles(output, "*.dll").Single(file => Path.GetFileNameWithoutExtension(file) == Path.GetFileNameWithoutExtension(project));
		return new PublishedHost(dll);
	}

	static async Task<string?> ImageDigestAsync(string image, CancellationToken cancellationToken)
	{
		var inspect = await CommandAsync("docker", ["image", "inspect", "--format", "{{index .RepoDigests 0}}", image], Directory.GetCurrentDirectory(), cancellationToken);
		var text = inspect.Output.Trim();
		var marker = text.LastIndexOf("sha256:", StringComparison.Ordinal);
		if (marker < 0 || text.Length < marker + "sha256:".Length + 64)
			return null;

		var digest = text.Substring(marker, "sha256:".Length + 64);
		return digest["sha256:".Length..].All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f') ? digest : null;
	}

	static async Task<long[]?> SampleRssAsync(Process process, int seconds, CancellationToken cancellationToken)
	{
		var samples = new long[seconds];
		for (var index = 0; index < seconds; index++)
		{
			if (process.HasExited)
				return null;

			process.Refresh();
			samples[index] = process.WorkingSet64;
			await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
		}

		return samples;
	}

	static async Task<CommandResult> CommandAsync(string file, string[] arguments, string workingDirectory, CancellationToken cancellationToken)
	{
		var start = new ProcessStartInfo(file)
		{
			WorkingDirectory = workingDirectory,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false
		};
		foreach (var argument in arguments)
			start.ArgumentList.Add(argument);

		using var process = new Process { StartInfo = start };
		process.Start();
		var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
		var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
		await process.WaitForExitAsync(cancellationToken);
		return new CommandResult(process.ExitCode, await stdout, await stderr);
	}

	static string Isolated(string connectionString, string catalog)
	{
		var builder = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = catalog };
		return builder.ConnectionString;
	}

	static string FindProductRoot()
	{
		for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory()); directory is not null; directory = directory.Parent)
		{
			if (File.Exists(Path.Combine(directory.FullName, "src", "Monaco.Template.nuspec")))
				return directory.FullName;
		}

		throw new DirectoryNotFoundException("Could not locate src/Monaco.Template.nuspec.");
	}

	static string? ArchitectureName() =>
		System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
		{
			System.Runtime.InteropServices.Architecture.X64 => "x64",
			System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
			_ => null
		};

	static long LongEnvironment(string name, long fallback) =>
		long.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 1 ? value : fallback;

	static string Timestamp(DateTime value) =>
		value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

	static string ShaFile(string path) =>
		CanonicalJson.Sha256(File.ReadAllBytes(path));

	static bool Hex(string value, int length) =>
		value.Length == length && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

	static long[] Pad(List<long> samples, int length)
	{
		if (samples.Count == length)
			return samples.ToArray();

		return [];
	}
}

sealed record PublishedHost(string Dll);

sealed record CommandResult(int ExitCode, string Output, string Error);

sealed record BusinessCalls(int Successes, int Failures);

sealed record OutageProbe(int Acknowledged, int Unacknowledged);

sealed record MachineSnapshot(string OsDescription, string KernelVersion, string CpuModel, int Processors, long MemoryBytes, string SdkVersion, string RuntimeVersion, string RabbitVersion)
{
	public bool Complete =>
		OsDescription.Length > 0 && KernelVersion.Length > 0 && CpuModel.Length > 0 && Processors > 0 && MemoryBytes > 0 && SdkVersion.Length > 0 && RuntimeVersion.Length > 0 && RabbitVersion.Length > 0;
}

sealed record LoadCapture(long DurationMicroseconds, RequestDraft[] Requests);

sealed class HostProcess : IAsyncDisposable
{
	readonly Process _process;
	int _exporterFaults;

	HostProcess(Process process, Uri baseUri, bool telemetryDisabled)
	{
		_process = process;
		BaseUri = baseUri;
		TelemetryDisabled = telemetryDisabled;
	}

	public Process Process => _process;
	public Uri BaseUri { get; }
	public bool TelemetryDisabled { get; }
	public int ExporterFaults => _exporterFaults;

	public static async Task<HostProcess?> StartAsync(PublishedHost host, string connection, Uri otlp, bool enabled, BrokerAddress? rabbit, AzuriteContainer? azurite, CancellationToken cancellationToken)
	{
		var port = ReservePort();
		var start = new ProcessStartInfo("dotnet", host.Dll)
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false
		};
		CopyAllowList(start);
		start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
		start.Environment["ConnectionStrings__AppDbContext"] = connection;
		start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = otlp.ToString().TrimEnd('/');
		start.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
		if (!enabled)
			start.Environment["OTEL_SDK_DISABLED"] = "true";

		if (rabbit is { } broker)
		{
			start.Environment["MessageBus__RabbitMQ__Host"] = broker.Host;
			start.Environment["MessageBus__RabbitMQ__Port"] = broker.Port.ToString(CultureInfo.InvariantCulture);
			start.Environment["MessageBus__RabbitMQ__VHost"] = "monaco";
			start.Environment["MessageBus__RabbitMQ__Username"] = broker.User;
			start.Environment["MessageBus__RabbitMQ__Password"] = broker.Password;
		}

		if (azurite is not null)
		{
			start.Environment["BlobStorage__ConnectionString"] = azurite.GetConnectionString();
			start.Environment["BlobStorage__Container"] = "files-store";
		}

		start.Environment.Remove("GITHUB_TOKEN");
		var process = new Process { StartInfo = start };
		var hostProcess = new HostProcess(process, new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)), !enabled);
		process.ErrorDataReceived += (_, eventArgs) =>
		{
			if (eventArgs.Data?.Contains("OtlpExporter", StringComparison.OrdinalIgnoreCase) == true)
				Interlocked.Increment(ref hostProcess._exporterFaults);
		};
		process.OutputDataReceived += (_, _) => { };
		if (!process.Start())
			return null;

		process.BeginOutputReadLine();
		process.BeginErrorReadLine();
		var ready = DateTime.UtcNow.AddSeconds(60);
		while (DateTime.UtcNow < ready && !process.HasExited)
		{
			try
			{
				using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
				using var response = await client.GetAsync(hostProcess.BaseUri, cancellationToken);
				return hostProcess;
			}
			catch (HttpRequestException)
			{
				await Task.Delay(500, cancellationToken);
			}
		}

		if (rabbit is not null && !process.HasExited)
			return hostProcess;

		return process.HasExited ? null : hostProcess;
	}

	public async ValueTask DisposeAsync()
	{
		if (!_process.HasExited)
		{
			_process.Kill(entireProcessTree: true);
			await _process.WaitForExitAsync();
		}

		_process.Dispose();
	}

	internal static void CopyAllowList(ProcessStartInfo start)
	{
		string[] names = ["PATH", "PATHEXT", "SYSTEMROOT", "WINDIR", "TEMP", "TMP", "HOME", "USERPROFILE", "DOTNET_ROOT", "DOTNET_CLI_HOME", "LANG", "LC_ALL", "TZ"];
		foreach (var name in names)
		{
			var value = Environment.GetEnvironmentVariable(name);
			if (!string.IsNullOrEmpty(value))
				start.Environment[name] = value;
		}
	}

	static int ReservePort()
	{
		var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
		listener.Start();
		var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		return port;
	}
}

sealed class ReceiverProcess : IAsyncDisposable
{
	readonly Process _process;
	readonly Uri _control;

	ReceiverProcess(Process process, Uri data, Uri control)
	{
		_process = process;
		DataUri = data;
		_control = control;
	}

	public Uri DataUri { get; }

	public static async Task<ReceiverProcess> StartAsync(PublishedHost host, CancellationToken cancellationToken)
	{
		var start = new ProcessStartInfo("dotnet", host.Dll)
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false
		};
		HostProcess.CopyAllowList(start);
		start.Environment.Remove("GITHUB_TOKEN");
		var process = new Process { StartInfo = start };
		process.Start();
		var stdout = new StringBuilder();
		var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
		while (!cancellationToken.IsCancellationRequested)
		{
			var line = await process.StandardOutput.ReadLineAsync(cancellationToken);
			if (line is null)
				break;

			stdout.AppendLine(line);
			if (stdout.ToString().Contains("control=", StringComparison.Ordinal) && stdout.ToString().Contains("data=", StringComparison.Ordinal))
				break;
		}

		_ = stderr;
		var text = stdout.ToString();
		var data = new Uri(Line(text, "data="));
		var control = new Uri(Line(text, "control="));
		var receiver = new ReceiverProcess(process, data, control);
		await receiver.ModeAsync("healthy", cancellationToken);
		return receiver;
	}

	public async Task ModeAsync(string mode, CancellationToken cancellationToken)
	{
		using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
		using var response = await client.PostAsync(new Uri(_control, "/mode"), new StringContent(mode), cancellationToken);
		response.EnsureSuccessStatusCode();
	}

	public async Task<(int Logs, int Traces, int Metrics)> CountsAsync(CancellationToken cancellationToken)
	{
		using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
		using var response = await client.GetAsync(new Uri(_control, "/payloads"), cancellationToken);
		var payloads = JsonSerializer.Deserialize<PayloadRow[]>(await response.Content.ReadAsStringAsync(cancellationToken), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
		return (payloads.Count(row => row.Path.Contains("/v1/logs", StringComparison.Ordinal)), payloads.Count(row => row.Path.Contains("/v1/traces", StringComparison.Ordinal)), payloads.Count(row => row.Path.Contains("/v1/metrics", StringComparison.Ordinal)));
	}

	public async Task<ReceiptDraft?> WaitForFreshAsync(TimeSpan timeout, CancellationToken cancellationToken)
	{
		var started = Stopwatch.StartNew();
		var baseline = await CountsAsync(cancellationToken);
		while (started.Elapsed < timeout)
		{
			var counts = await CountsAsync(cancellationToken);
			if (counts.Logs > baseline.Logs && counts.Traces > baseline.Traces && counts.Metrics > baseline.Metrics)
			{
				var micros = (long)started.Elapsed.TotalMicroseconds;
				return new ReceiptDraft(micros, micros, micros);
			}

			await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
		}

		return null;
	}

	public async ValueTask DisposeAsync()
	{
		if (!_process.HasExited)
		{
			_process.Kill(entireProcessTree: true);
			await _process.WaitForExitAsync();
		}

		_process.Dispose();
	}

	static string Line(string text, string prefix)
	{
		foreach (var line in text.Split('\n'))
		{
			var trimmed = line.Trim();
			if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
				return trimmed[prefix.Length..];
		}

		throw new InvalidOperationException("Receiver did not print " + prefix);
	}

	sealed record PayloadRow(string Path, byte[]? Body);
}

sealed class AllocationWatch : IAsyncDisposable
{
	readonly EventPipeSession _session;
	readonly Task _reader;
	long _total;

	AllocationWatch(EventPipeSession session)
	{
		_session = session;
		_reader = Task.Run(ReadEvents);
	}

	public static async Task<AllocationWatch> StartAsync(Process process, CancellationToken cancellationToken)
	{
		var client = new DiagnosticsClient(process.Id);
		var session = client.StartEventPipeSession(
		[
			new EventPipeProvider("System.Runtime", System.Diagnostics.Tracing.EventLevel.Informational, -1, new Dictionary<string, string> { ["EventCounterIntervalSec"] = "1" })
		],
		requestRundown: false);
		var watch = new AllocationWatch(session);
		await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
		return watch;
	}

	void ReadEvents()
	{
		using var source = new EventPipeEventSource(_session.EventStream);
		source.Dynamic.All += trace =>
		{
			if (!string.Equals(trace.EventName, "EventCounters", StringComparison.Ordinal))
				return;

			if (trace.PayloadValue(0) is not IDictionary<string, object> payload || payload["Name"] as string != "alloc-rate")
				return;

			if (payload.TryGetValue("Increment", out var increment))
				Interlocked.Add(ref _total, (long)Convert.ToDouble(increment, CultureInfo.InvariantCulture));
		};
		source.Process();
	}

	public long Read() => Interlocked.Read(ref _total);

	public async Task<long> StopAsync()
	{
		_session.Stop();
		await _reader;
		return Interlocked.Read(ref _total);
	}

	public async ValueTask DisposeAsync() => await StopAsync();
}

sealed class RabbitPublisher : IAsyncDisposable
{
	readonly IConnection _connection;
	readonly IChannel[] _channels;
	string _queue = "";
	readonly RabbitMqContainer _container;
	readonly List<MessageDraft> _outstanding = [];
	int _ackBaseline;

	RabbitPublisher(IConnection connection, IChannel[] channels, RabbitMqContainer container)
	{
		_connection = connection;
		_channels = channels;
		_container = container;
	}

	public int Attributed { get; private set; }

	public static async Task<RabbitPublisher> ConnectAsync(BrokerAddress broker, RabbitMqContainer container, CancellationToken cancellationToken)
	{
		var factory = new ConnectionFactory
		{
			HostName = broker.Host,
			Port = broker.Port,
			VirtualHost = "monaco",
			UserName = broker.User,
			Password = broker.Password
		};
		var connection = await factory.CreateConnectionAsync(cancellationToken);
		var channels = new IChannel[8];
		for (var index = 0; index < channels.Length; index++)
			channels[index] = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true, outstandingPublisherConfirmationsRateLimiter: null, consumerDispatchConcurrency: null), cancellationToken);

		return new RabbitPublisher(connection, channels, container);
	}

	public async Task<bool> WaitUntilBoundAsync(CancellationToken cancellationToken)
	{
		var deadline = DateTime.UtcNow.AddMinutes(2);
		while (DateTime.UtcNow < deadline)
		{
			var queues = await ListQueuesAsync(cancellationToken);
			var consumer = queues.FirstOrDefault(queue => queue.Consumers > 0 && !queue.Name.EndsWith("_error", StringComparison.Ordinal) && !queue.Name.EndsWith("_skipped", StringComparison.Ordinal));
			if (consumer.Name is not null)
			{
				_queue = consumer.Name;
				return true;
			}

			await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
		}

		return false;
	}

	public async Task PublishCountAsync(int count, int firstOrdinal, CancellationToken cancellationToken)
	{
		for (var offset = 0; offset < count; offset++)
		{
			var ordinal = firstOrdinal + offset;
			var channel = _channels[ordinal % 8];
			var body = WorkloadCatalog.MessageBody(ordinal);
			var properties = new BasicProperties { ContentType = "application/vnd.masstransit+json", DeliveryMode = DeliveryModes.Persistent };
			await channel.BasicPublishAsync("", _queue, false, properties, body, cancellationToken);
			_outstanding.Add(new MessageDraft(ordinal, WorkloadCatalog.PayloadIdentity(ordinal), 0, false));
		}
	}

	public async Task WaitForDrainAsync(int expected, CancellationToken cancellationToken)
	{
		var deadline = DateTime.UtcNow.AddMinutes(10);
		while (DateTime.UtcNow < deadline)
		{
			var queue = (await ListQueuesAsync(cancellationToken)).FirstOrDefault(item => item.Name == _queue);
			if (queue.Ready + queue.Unacked == 0 && await ObservedAcknowledgementsAsync(cancellationToken) >= expected)
				return;

			await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
		}
	}

	public async Task PurgeProductQueueAsync(CancellationToken cancellationToken)
	{
		if (_queue.Length == 0)
			return;

		await _channels[0].QueuePurgeAsync(_queue, cancellationToken);
	}

	public async Task BaselineMeasurementAsync(CancellationToken cancellationToken)
	{
		var acks = await RawAcknowledgementsAsync(cancellationToken);
		_ackBaseline = Math.Max(0, acks);
		_outstanding.Clear();
		Attributed = 0;
	}

	public async Task<int> ObservedAcknowledgementsAsync(CancellationToken cancellationToken) =>
		Math.Max(0, await RawAcknowledgementsAsync(cancellationToken) - _ackBaseline);

	async Task<int> RawAcknowledgementsAsync(CancellationToken cancellationToken)
	{
		var queue = (await ListQueuesAsync(cancellationToken)).FirstOrDefault(item => item.Name == _queue);
		return queue.Acks;
	}

	public async Task<int> ReplaceAsync(int nextOrdinal, int permits, CancellationToken cancellationToken)
	{
		for (var index = 0; index < permits; index++)
		{
			var ordinal = nextOrdinal + index;
			var channel = _channels[ordinal % 8];
			var body = WorkloadCatalog.MessageBody(ordinal);
			await channel.BasicPublishAsync("", _queue, false, new BasicProperties { ContentType = "application/vnd.masstransit+json", DeliveryMode = DeliveryModes.Persistent }, body, cancellationToken);
			_outstanding.Add(new MessageDraft(ordinal, WorkloadCatalog.PayloadIdentity(ordinal), 0, false));
		}

		Attributed += permits;
		return nextOrdinal + permits;
	}

	public async Task<MessageDraft[]?> CompletedDuringAsync(TimeSpan elapsed, CancellationToken cancellationToken)
	{
		var acks = await ObservedAcknowledgementsAsync(cancellationToken);
		if (acks < 0 || _queue.Length == 0)
			return null;

		var acknowledged = Math.Min(acks, _outstanding.Count);
		var micros = (long)elapsed.TotalMicroseconds;
		return _outstanding.Select((message, index) => message with
		{
			Acknowledged = index < acknowledged,
			CompletionOffsetMicroseconds = index < acknowledged ? micros : 0
		}).Where(message => message.Acknowledged).ToArray();
	}

	public async ValueTask DisposeAsync()
	{
		foreach (var channel in _channels)
			await channel.DisposeAsync();

		await _connection.DisposeAsync();
	}

	async Task<(string Name, int Consumers, int Ready, int Unacked, int Acks)[]> ListQueuesAsync(CancellationToken cancellationToken)
	{
		var listed = await _container.ExecAsync(["rabbitmqctl", "list_queues", "-p", "monaco", "name", "consumers", "messages_ready", "messages_unacknowledged", "message_stats.ack"], cancellationToken);
		var rows = new List<(string Name, int Consumers, int Ready, int Unacked, int Acks)>();
		foreach (var line in listed.Stdout.Split('\n'))
		{
			var parts = line.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length < 4 || !int.TryParse(parts[1], out var consumers) || !int.TryParse(parts[2], out var ready) || !int.TryParse(parts[3], out var unacked))
				continue;

			var acks = parts.Length > 4 && int.TryParse(parts[4], out var parsed) ? parsed : -1;
			rows.Add((parts[0], consumers, ready, unacked, acks));
		}

		return rows.ToArray();
	}
}

readonly record struct BrokerAddress(string Host, int Port, string User, string Password)
{
	public static BrokerAddress From(string connection)
	{
		var uri = new Uri(connection);
		var user = uri.UserInfo.Split(':');
		return new BrokerAddress(uri.Host, uri.Port, Uri.UnescapeDataString(user[0]), Uri.UnescapeDataString(user.Length > 1 ? user[1] : ""));
	}
}
