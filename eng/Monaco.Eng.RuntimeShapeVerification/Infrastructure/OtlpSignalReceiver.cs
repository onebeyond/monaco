using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Monaco.Eng.RuntimeShapeVerification.Infrastructure;

[ExcludeFromCodeCoverage]
public sealed class OtlpSignalReceiver : IAsyncDisposable
{
	private readonly WebApplication _application;
	private readonly ConcurrentQueue<OtlpEntry> _entries;
	private readonly IContainer? _grpcBridge;
	private readonly string? _bridgeConfigPath;

	private OtlpSignalReceiver(WebApplication application,
							   ConcurrentQueue<OtlpEntry> entries,
							   IContainer? grpcBridge,
							   string? bridgeConfigPath,
							   string? grpcEndpoint)
	{
		_application = application;
		_entries = entries;
		_grpcBridge = grpcBridge;
		_bridgeConfigPath = bridgeConfigPath;
		HttpEndpoint = application.Urls.Single();
		GrpcEndpoint = grpcEndpoint;
	}

	public const string ProductionAuthorization = "Bearer runtime-shape-verify";

	public string HttpEndpoint { get; }

	public string? GrpcEndpoint { get; }

	public static Task EnsureDevelopmentPortFreeAsync() =>
		FreeHostPortAsync();

	public static async Task<OtlpSignalReceiver> StartDevelopmentAsync()
	{
		var http = await StartHttpCoreAsync();
		IContainer? bridge = null;
		string? configPath = null;
		var grpcHostPort = NextDevelopmentHostPort();
		try
		{
			var hostPort = new Uri(http.HttpEndpoint).Port;
			var config = $$"""
						   receivers:
						     otlp:
						       protocols:
						         grpc:
						           endpoint: 0.0.0.0:4317
						   exporters:
						     otlphttp:
						       endpoint: http://host.docker.internal:{{hostPort}}
						       compression: none
						       tls:
						         insecure: true
						   service:
						     pipelines:
						       traces:
						         receivers: [otlp]
						         exporters: [otlphttp]
						       metrics:
						         receivers: [otlp]
						         exporters: [otlphttp]
						       logs:
						         receivers: [otlp]
						         exporters: [otlphttp]
						   """;
			configPath = Path.Combine(Path.GetTempPath(), $"otel-bridge-{Guid.NewGuid():N}.yaml");
			await File.WriteAllTextAsync(configPath, config);
			bridge = new ContainerBuilder("otel/opentelemetry-collector-contrib:0.120.0").WithPortBinding(grpcHostPort.Port, 4317)
																						 .WithBindMount(configPath, "/etc/otelcol-contrib/config.yaml")
																						 .WithCommand("--config=/etc/otelcol-contrib/config.yaml")
																						 .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Everything is ready"))
																						 .Build();
			grpcHostPort.Dispose();
			await bridge.StartAsync();
			var mappedPort = bridge.GetMappedPublicPort(4317);
			if (mappedPort == 4317)
				throw new InvalidOperationException("A development receiver must not bind host port 4317.");

			return new(http._application, http._entries, bridge, configPath, $"http://127.0.0.1:{mappedPort}");
		}
		catch
		{
			grpcHostPort.Dispose();
			if (bridge is not null)
			{
				try
				{
					await bridge.DisposeAsync();
				}
				catch
				{
					// A bridge disposal failure must not skip the HTTP receiver or the config file.
				}
			}

			try
			{
				await http.DisposeAsync();
			}
			catch
			{
				// An HTTP disposal failure must not skip the config file.
			}

			if (configPath is not null)
			{
				try
				{
					File.Delete(configPath);
				}
				catch
				{
					// best effort
				}
			}

			throw;
		}
	}

	private static LoopbackPortReservation NextDevelopmentHostPort() =>
		LoopbackPortReservation.Reserve();

	private static async Task FreeHostPortAsync()
	{
		// Aborted runs leave collector containers. The suite lease calls this once, before any host set starts.
		try
		{
			var list = new System.Diagnostics.ProcessStartInfo("docker", "ps -q --filter ancestor=otel/opentelemetry-collector-contrib:0.120.0")
						{
							RedirectStandardOutput = true,
							UseShellExecute = false,
							CreateNoWindow = true
						};
			using var listProcess = System.Diagnostics.Process.Start(list);
			if (listProcess is not null)
			{
				var ids = await listProcess.StandardOutput.ReadToEndAsync();
				await listProcess.WaitForExitAsync();
				foreach (var id in ids.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
				{
					using var rm = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("docker", $"rm -f {id}")
																	{
																		RedirectStandardOutput = true,
																		RedirectStandardError = true,
																		UseShellExecute = false,
																		CreateNoWindow = true
																	});
					if (rm is not null)
						await rm.WaitForExitAsync();
				}
			}
		}
		catch
		{
			// Best-effort cleanup only.
		}
	}

	public static Task<OtlpSignalReceiver> StartProductionAsync() =>
		StartHttpCoreAsync();

	private static async Task<OtlpSignalReceiver> StartHttpCoreAsync()
	{
		var entries = new ConcurrentQueue<OtlpEntry>();
		var builder = WebApplication.CreateBuilder();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		var app = builder.Build();
		app.MapPost("/{**path}", async context =>
								 {
									 await using var body = new MemoryStream();
									 await context.Request.Body.CopyToAsync(body);
									 entries.Enqueue(new(context.Request.Path,
														 body.ToArray(),
														 context.Request.Headers.Authorization.ToString()));
									 context.Response.StatusCode = StatusCodes.Status200OK;
								 });
		await app.StartAsync();
		return new(app, entries, null, null, null);
	}

	public IReadOnlyDictionary<string, string?> ProductionOverrideConfiguration(string? headers = null)
	{
		// PO may only retarget via OTEL_EXPORTER_OTLP_*; no other OTEL_* developer overrides.
		var values = new Dictionary<string, string?>
					 {
						 ["OTEL_EXPORTER_OTLP_ENDPOINT"] = HttpEndpoint,
						 ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf"
					 };
		if (!string.IsNullOrEmpty(headers))
			values["OTEL_EXPORTER_OTLP_HEADERS"] = headers;

		return values;
	}

	public void Clear() =>
		_entries.Clear();

	public async Task WaitUntilAsync(Func<bool> predicate, int attempts = 150, Func<string>? describe = null)
	{
		for (var attempt = 0; attempt < attempts && !predicate(); attempt++)
			await Task.Delay(100);

		if (!predicate())
			throw new TimeoutException($"OTLP receiver did not observe the expected payload in time. {describe?.Invoke()}");
	}

	public bool SawAuthorization(string expected) =>
		_entries.Any(entry => string.Equals(entry.Authorization, expected, StringComparison.Ordinal));

	public double? CounterSum(string serviceName, string meterName, string instrumentName)
	{
		double? max = null;
		foreach (var sum in _entries.Where(entry => entry.Path == "/v1/metrics")
									.SelectMany(entry => SafeDecode(() => OtlpProtobuf.ReadCounterSums(entry.Payload))))
		{
			if (sum.ServiceName != serviceName || sum.MeterName != meterName || sum.Name != instrumentName)
				continue;

			max = max is null ? sum.Value : Math.Max(max.Value, sum.Value);
		}

		return max;
	}

	public string Describe()
	{
		var services = GetServiceNames()
					   .Concat(GetLogs().Select(log => log.ServiceName))
					   .Where(name => name.Length > 0)
					   .Distinct(StringComparer.Ordinal);
		var sums = _entries.Where(entry => entry.Path == "/v1/metrics")
						   .SelectMany(entry => SafeDecode(() => OtlpProtobuf.ReadCounterSums(entry.Payload)))
						   .Where(sum => sum.Name == "company.successful_creations" || sum.MeterName.EndsWith(".Application", StringComparison.Ordinal))
						   .Select(sum => $"{sum.ServiceName}/{sum.MeterName}/{sum.Name}={sum.Value.ToString(CultureInfo.InvariantCulture)}");
		return $"services=[{string.Join(", ", services)}] company=[{string.Join(", ", sums)}] entries={_entries.Count}";
	}

	public IReadOnlyCollection<string> GetServiceNames() =>
	[
		.. GetSpans().Select(span => span.ServiceName)
					 .Concat(GetMetrics().Select(metric => metric.ServiceName))
					 .Where(name => name.Length > 0)
					 .Distinct(StringComparer.Ordinal)
	];

	public bool HasSignalKindsFor(string serviceName) =>
		GetSpans().Any(span => span.ServiceName == serviceName) &&
		GetMetrics().Any(metric => metric.ServiceName == serviceName) &&
		GetLogs().Any(log => log.ServiceName == serviceName);

	internal bool HasSpans(string serviceName) =>
		GetSpans().Any(span => span.ServiceName == serviceName);

	internal bool HasLogs(string serviceName) =>
		GetLogs().Any(log => log.ServiceName == serviceName);

	internal bool HasMetrics(string serviceName) =>
		GetMetrics().Any(metric => metric.ServiceName == serviceName);

	internal bool HasMeterPoint(string serviceName, string meterName) =>
		GetMetrics()
			.Where(resource => resource.ServiceName == serviceName)
			.SelectMany(resource => resource.Instruments)
			.Any(instrument => instrument.MeterName == meterName);

	public bool HasCounter(string serviceName, string meterName, string instrumentName) =>
		GetMetrics()
			.Where(resource => resource.ServiceName == serviceName)
			.SelectMany(resource => resource.Instruments)
			.Any(instrument => instrument.MeterName == meterName && instrument.Name == instrumentName);

	internal IReadOnlyList<DecodedSpan> GetSpans() =>
	[
		.. _entries.Where(entry => entry.Path == "/v1/traces")
				   .SelectMany(entry => SafeDecode(() => OtlpProtobuf.ReadSpans(entry.Payload)))
	];

	internal IReadOnlyList<DecodedLogRecord> GetLogs() =>
	[
		.. _entries.Where(entry => entry.Path == "/v1/logs")
				   .SelectMany(entry => SafeDecode(() => OtlpProtobuf.ReadLogs(entry.Payload)))
	];

	internal IReadOnlyList<DecodedMetricsResource> GetMetrics() =>
	[
		.. _entries.Where(entry => entry.Path == "/v1/metrics")
				   .SelectMany(entry => SafeDecode(() => OtlpProtobuf.ReadMetrics(entry.Payload)))
	];

	private static IEnumerable<T> SafeDecode<T>(Func<IReadOnlyList<T>> decode)
	{
		try
		{
			return decode();
		}
		catch (InvalidOperationException)
		{
			return [];
		}
		catch (InvalidProtocolBufferException)
		{
			return [];
		}
	}

	public async ValueTask DisposeAsync()
	{
		await _application.DisposeAsync();
		if (_grpcBridge is not null)
			await _grpcBridge.DisposeAsync();
		if (_bridgeConfigPath is not null)
			try
			{
				File.Delete(_bridgeConfigPath);
			}
			catch
			{
				// best effort
			}
	}

	private sealed record OtlpEntry(string Path, byte[] Payload, string Authorization);
}

[ExcludeFromCodeCoverage]
internal sealed record DecodedAttribute(string Key, string Value);

[ExcludeFromCodeCoverage]
internal sealed record DecodedSpanEvent(string Name, IReadOnlyList<DecodedAttribute> Attributes);

[ExcludeFromCodeCoverage]
internal sealed record DecodedSpan(string ServiceName,
								   string ScopeName,
								   string Name,
								   string TraceId,
								   string SpanId,
								   string ParentSpanId,
								   IReadOnlyList<DecodedAttribute> Attributes,
								   IReadOnlyList<DecodedSpanEvent> Events);

[ExcludeFromCodeCoverage]
internal sealed record DecodedLogRecord(string ServiceName, string TraceId, string Body, IReadOnlyList<DecodedAttribute> Attributes);

[ExcludeFromCodeCoverage]
internal sealed record DecodedMetricsResource(string ServiceName, IReadOnlyList<DecodedInstrument> Instruments);

[ExcludeFromCodeCoverage]
internal sealed record DecodedInstrument(string MeterName, string Name);

[ExcludeFromCodeCoverage]
internal sealed record DecodedCounterSum(string ServiceName, string MeterName, string Name, double Value);

[ExcludeFromCodeCoverage]
internal static class OtlpProtobuf
{
	internal static IReadOnlyList<DecodedSpan> ReadSpans(byte[] payload)
	{
		var spans = new List<DecodedSpan>();
		foreach (var resourceSpans in ReadRepeatedMessages(payload, fieldNumber: 1))
		{
			var serviceName = string.Empty;
			var scopeSpans = new List<byte[]>();
			foreach (var (field, message) in ReadFields(resourceSpans))
				switch (field)
				{
					case 1:
						serviceName = ReadServiceName(message);
						break;
					case 2:
						scopeSpans.Add(message);
						break;
				}

			foreach (var scopePayload in scopeSpans)
			{
				var scopeName = string.Empty;
				var spanPayloads = new List<byte[]>();
				foreach (var (scopeField, scopeMessage) in ReadFields(scopePayload))
					switch (scopeField)
					{
						case 1:
							scopeName = ReadInstrumentationScopeName(scopeMessage);
							break;
						case 2:
							spanPayloads.Add(scopeMessage);
							break;
					}

				spans.AddRange(spanPayloads.Select(spanPayload =>
												   {
													   var name = string.Empty;
													   var traceId = string.Empty;
													   var spanId = string.Empty;
													   var parentSpanId = string.Empty;
													   var attributes = new List<DecodedAttribute>();
													   var events = new List<DecodedSpanEvent>();
													   foreach (var (field, message) in ReadFields(spanPayload))
														   switch (field)
														   {
															   case 1:
																   traceId = ToHex(message);
																   break;
															   case 2:
																   spanId = ToHex(message);
																   break;
															   case 4:
																   parentSpanId = ToHex(message);
																   break;
															   case 5:
																   name = Encoding.UTF8.GetString(message);
																   break;
															   case 9:
																   attributes.Add(ReadAttribute(message));
																   break;
															   case 11:
																   events.Add(ReadSpanEvent(message));
																   break;
														   }

													   return new DecodedSpan(serviceName,
																			  scopeName,
																			  name,
																			  traceId,
																			  spanId,
																			  parentSpanId,
																			  attributes,
																			  events);
												   }));
			}
		}

		return spans;
	}

	internal static IReadOnlyList<DecodedLogRecord> ReadLogs(byte[] payload)
	{
		var logs = new List<DecodedLogRecord>();
		foreach (var resourceLogs in ReadRepeatedMessages(payload, fieldNumber: 1))
		{
			var serviceName = string.Empty;
			foreach (var (field, message) in ReadFields(resourceLogs))
				switch (field)
				{
					case 1:
						serviceName = ReadServiceName(message);
						break;
					case 2:
						foreach (var (scopeField, scopeMessage) in ReadFields(message))
							if (scopeField == 2)
							{
								var body = string.Empty;
								var traceId = string.Empty;
								var attributes = new List<DecodedAttribute>();
								foreach (var (logField, logMessage) in ReadFields(scopeMessage))
									switch (logField)
									{
										case 5:
											body = ReadAnyValue(logMessage);
											break;
										case 6:
											attributes.Add(ReadAttribute(logMessage));
											break;
										case 9:
											traceId = ToHex(logMessage);
											break;
									}

								logs.Add(new(serviceName,
											 traceId,
											 body,
											 attributes));
							}

						break;
				}
		}

		return logs;
	}

	internal static IReadOnlyList<DecodedCounterSum> ReadCounterSums(byte[] payload)
	{
		var sums = new List<DecodedCounterSum>();
		foreach (var resourceMetrics in ReadRepeatedMessages(payload, fieldNumber: 1))
		{
			var serviceName = string.Empty;
			foreach (var (field, message) in ReadFields(resourceMetrics))
				switch (field)
				{
					case 1:
						serviceName = ReadServiceName(message);
						break;
					case 2:
						var meterName = string.Empty;
						foreach (var (scopeField, scopeMessage) in ReadFields(message))
							switch (scopeField)
							{
								case 1:
									meterName = ReadInstrumentationScopeName(scopeMessage);
									break;
								case 2:
									var metricName = string.Empty;
									double? value = null;
									foreach (var (metricField, metricMessage) in ReadFields(scopeMessage))
										switch (metricField)
										{
											case 1:
												metricName = Encoding.UTF8.GetString(metricMessage);
												break;
											case 7:
												value = MaxSum(metricMessage);
												break;
										}

									if (metricName.Length > 0 && value is not null)
										sums.Add(new(serviceName, meterName, metricName, value.Value));
									break;
							}

						break;
				}
		}

		return sums;
	}

	private static double? MaxSum(byte[] sumPayload)
	{
		double? max = null;
		foreach (var (field, message) in ReadFields(sumPayload))
		{
			if (field != 1)
				continue;

			foreach (var (pointField, pointMessage) in ReadFields(message))
			{
				// OTLP NumberDataPoint stores integer sums in field 6 (sfixed64). Field 5 is exemplars.
				double? point = pointField switch
								{
									4 when pointMessage.Length == 8 => BitConverter.ToDouble(pointMessage, 0),
									6 when pointMessage.Length == 8 => BitConverter.ToInt64(pointMessage, 0),
									_ => null
								};
				if (point is null)
					continue;

				max = max is null ? point : Math.Max(max.Value, point.Value);
			}
		}

		return max;
	}

	internal static IReadOnlyList<DecodedMetricsResource> ReadMetrics(byte[] payload)
	{
		var resources = new List<DecodedMetricsResource>();
		foreach (var resourceMetrics in ReadRepeatedMessages(payload, fieldNumber: 1))
		{
			var serviceName = string.Empty;
			var instruments = new List<DecodedInstrument>();
			foreach (var (field, message) in ReadFields(resourceMetrics))
				switch (field)
				{
					case 1:
						serviceName = ReadServiceName(message);
						break;
					case 2:
						var meterName = string.Empty;
						foreach (var (scopeField, scopeMessage) in ReadFields(message))
							switch (scopeField)
							{
								case 1:
									meterName = ReadInstrumentationScopeName(scopeMessage);
									break;
								case 2:
									foreach (var (metricField, metricMessage) in ReadFields(scopeMessage))
										if (metricField == 1)
											instruments.Add(new(meterName, Encoding.UTF8.GetString(metricMessage)));
									break;
							}

						break;
				}

			resources.Add(new(serviceName, instruments));
		}

		return resources;
	}

	private static string ReadServiceName(byte[] payload)
	{
		foreach (var (field, message) in ReadFields(payload))
			if (field == 1)
			{
				var attribute = ReadKeyValue(message);
				if (attribute.Key == "service.name")
					return attribute.Value;
			}

		return string.Empty;
	}

	private static string ToHex(byte[] message) =>
		Convert.ToHexString(message).ToLowerInvariant();

	private static string ReadInstrumentationScopeName(byte[] payload)
	{
		foreach (var (field, message) in ReadFields(payload))
			if (field == 1)
				return Encoding.UTF8.GetString(message);

		return string.Empty;
	}

	private static DecodedSpanEvent ReadSpanEvent(byte[] payload)
	{
		var name = string.Empty;
		var attributes = new List<DecodedAttribute>();
		foreach (var (field, message) in ReadFields(payload))
			switch (field)
			{
				case 2:
					name = Encoding.UTF8.GetString(message);
					break;
				case 3:
					attributes.Add(ReadAttribute(message));
					break;
			}

		return new(name, attributes);
	}

	private static DecodedAttribute ReadAttribute(byte[] payload)
	{
		var attribute = ReadKeyValue(payload);
		return new(attribute.Key, attribute.Value);
	}

	private static KeyValuePair<string, string> ReadKeyValue(byte[] payload)
	{
		var key = string.Empty;
		var value = string.Empty;
		foreach (var (field, message) in ReadFields(payload))
			switch (field)
			{
				case 1:
					key = Encoding.UTF8.GetString(message);
					break;
				case 2:
					value = ReadAnyValue(message);
					break;
			}

		return new(key, value);
	}

	private static string ReadAnyValue(byte[] payload)
	{
		foreach (var (field, message) in ReadFields(payload))
			return field switch
				   {
					   1 => Encoding.UTF8.GetString(message),
					   2 => message.Length > 0 && message[0] != 0 ? bool.TrueString : bool.FalseString,
					   3 => ReadVarint(message).ToString(),
					   4 => BitConverter.ToDouble(message, 0).ToString(CultureInfo.InvariantCulture),
					   _ => Convert.ToHexString(message)
				   };

		return string.Empty;
	}

	private static IEnumerable<byte[]> ReadRepeatedMessages(byte[] payload, int fieldNumber) =>
		ReadFields(payload).Where(field => field.Number == fieldNumber).Select(field => field.Message);

	private static IEnumerable<(int Number, byte[] Message)> ReadFields(byte[] payload)
	{
		var input = new CodedInputStream(payload);
		while (!input.IsAtEnd)
		{
			var tag = input.ReadTag();
			if (tag == 0)
				yield break;

			var number = WireFormat.GetTagFieldNumber(tag);
			yield return (number, ReadFieldValue(input, tag));
		}
	}

	private static byte[] ReadFieldValue(CodedInputStream input, uint tag) =>
		WireFormat.GetTagWireType(tag) switch
		{
			WireFormat.WireType.Varint => EncodeVarint(input.ReadUInt64()),
			WireFormat.WireType.Fixed64 => BitConverter.GetBytes(input.ReadFixed64()),
			WireFormat.WireType.LengthDelimited => input.ReadBytes().ToByteArray(),
			WireFormat.WireType.Fixed32 => BitConverter.GetBytes(input.ReadFixed32()),
			_ => throw new InvalidOperationException($"Unsupported OTLP wire type: {WireFormat.GetTagWireType(tag)}")
		};

	private static ulong ReadVarint(byte[] message)
	{
		var input = new CodedInputStream(message);
		return input.ReadUInt64();
	}

	private static byte[] EncodeVarint(ulong value)
	{
		using var stream = new MemoryStream(10);
		var output = new CodedOutputStream(stream);
		output.WriteUInt64(value);
		output.Flush();
		return stream.ToArray();
	}
}
