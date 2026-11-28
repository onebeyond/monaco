namespace Monaco.Eng.Characterization;

public sealed record ArmDraft
{
	public bool Enabled { get; init; }
	public long DurationMicroseconds { get; init; } = 1_000_000;
	public long CpuMicroseconds { get; init; } = 1_000_000;
	public long AllocatedBytes { get; init; } = 1_000_000;
	public long RssValue { get; init; } = 50_000_000;
	public long[]? RssSamples { get; init; }
	public long[] ElapsedMicros { get; init; } = [1_000, 2_000, 3_000, 4_000, 5_000];
	public int FailedCount { get; init; }
	public int AcknowledgedMessages { get; init; } = 100;
	public int FailedMessages { get; init; }
	public bool MissingMeasurement { get; init; }
	public RequestDraft[]? Requests { get; init; }
	public MessageDraft[]? Messages { get; init; }
}

public sealed record RequestDraft(long ElapsedMicroseconds,
								  int HttpStatusCode,
								  bool Success,
								  string RequestIdentitySha256,
								  string PayloadSha256);

public sealed record MessageDraft(int MessageOrdinal,
								  string PayloadIdentitySha256,
								  long CompletionOffsetMicroseconds,
								  bool Acknowledged);

public sealed record PairDraft(ArmDraft First, ArmDraft Second);

public sealed record ReceiptDraft(long Logs, long Traces, long Metrics);

public sealed record OutageDraft
{
	public long[]? HealthyRss { get; init; }
	public long[]? OutageRss { get; init; }
	public int BusinessSuccessfulWorkCount { get; init; } = 1;
	public int BusinessFailedBecauseOfTelemetryCount { get; init; }
	public int ExporterFailureOrDropDiagnosticCount { get; init; }
	public int RuntimeHostRestartCount { get; init; }
	public ReceiptDraft Before { get; init; } = new(10, 10, 10);
	public ReceiptDraft During { get; init; } = new(0, 0, 0);
	public ReceiptDraft? Recovery { get; init; } = new(1_000_000, 1_000_000, 1_000_000);
	public ReceiptDraft? FirstFresh { get; init; } = new(1_000_000, 1_000_000, 1_000_000);
	public bool Incomplete { get; init; }

	public static OutageDraft Flat() =>
		new();
}

public sealed record ExecutionDraft
{
	public string EventName { get; init; } = "workflow_dispatch";
	public long RunId { get; init; } = 42;
	public int RunAttempt { get; init; } = 1;
	public string CommitSha { get; init; } = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
	public string RefName { get; init; } = "refs/heads/main";
	public string GeneratedAtUtc { get; init; } = "2026-11-22T12:00:00.000Z";
	public string CompletedAtUtc { get; init; } = "2026-11-22T18:00:00.000Z";
	public string RunnerImage { get; init; } = "ubuntu-24.04";
	public string? Architecture { get; init; } = "x64";
	public string OsDescription { get; init; } = "Ubuntu 24.04.2 LTS";
	public string KernelVersion { get; init; } = "6.8.0-100-generic";
	public string CpuModel { get; init; } = "Example CPU";
	public int LogicalProcessorCount { get; init; } = 4;
	public long TotalMemoryBytes { get; init; } = 16L * 1024 * 1024 * 1024;
	public string DotnetSdkVersion { get; init; } = "10.0.100";
	public string DotnetRuntimeVersion { get; init; } = "10.0.0";
	public string RabbitMqVersion { get; init; } = "3.11.28";
	public string ReceiverVersion { get; init; } = "Monaco.Eng.FaultOtlpReceiver";
	public string PackageFileName { get; init; } = "Monaco.Template.1.0.0.nupkg";
	public string PackageSha256 { get; init; } = "1111111111111111111111111111111111111111111111111111111111111111";
	public string ApiBinarySha256 { get; init; } = "2222222222222222222222222222222222222222222222222222222222222222";
	public string WorkerBinarySha256 { get; init; } = "3333333333333333333333333333333333333333333333333333333333333333";
	public string SqlServerImageDigest { get; init; } = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
	public bool CaptureSubject { get; init; } = true;
	public bool CaptureEnvironment { get; init; } = true;
	public PairDraft[]? R3Pairs { get; init; }
	public PairDraft[]? R5Pairs { get; init; }
	public OutageDraft? R3Outage { get; init; }
	public OutageDraft? R5Outage { get; init; }
	public bool BusinessResultsEqual { get; init; } = true;
	public bool PersistenceStampsEqual { get; init; } = true;
	public bool CustomMetricRecordingEqual { get; init; } = true;
	public bool MessageCompletionEqual { get; init; } = true;
	public bool EnabledSignalsHealthy { get; init; } = true;
	public bool DisabledTelemetry { get; init; } = true;
	public bool ResetPerArm { get; init; } = true;
	public bool SameCommitAndBinaries { get; init; } = true;
	public bool SameBusinessCode { get; init; } = true;
	public bool SameWorkloadSequence { get; init; } = true;
	public bool OutageBusinessUnaffected { get; init; } = true;
	public bool OutageRecovered { get; init; } = true;
	public bool InvariantsEvaluated { get; init; } = true;
	public bool SetupWorkloadDrift { get; init; }
	public bool ExecutedWorkloadDrift { get; init; }
	public bool BinaryDrift { get; init; }
	public string[] Priors { get; init; } = [];

	public static ExecutionDraft Quiet()
	{
		return new ExecutionDraft
		{
			R3Pairs = Pairs(),
			R5Pairs = Pairs(),
			R3Outage = OutageDraft.Flat(),
			R5Outage = OutageDraft.Flat()
		};
	}

	public static PairDraft[] Pairs()
	{
		var pairs = new PairDraft[3];
		for (var index = 1; index <= 3; index++)
		{
			var enabled = new ArmDraft { Enabled = true };
			var disabled = new ArmDraft { Enabled = false };
			pairs[index - 1] = index % 2 == 0 ? new PairDraft(enabled, disabled) : new PairDraft(disabled, enabled);
		}

		return pairs;
	}
}
