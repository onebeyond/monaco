using AwesomeAssertions;
using Monaco.Eng.RuntimeShapeVerification.Fixtures;
using Monaco.Eng.RuntimeShapeVerification.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using Xunit;
using Xunit.Sdk;

namespace Monaco.Eng.RuntimeShapeVerification;

[ExcludeFromCodeCoverage]
public sealed class HostSetOverlapGuardTests
{
	[Fact]
	public async Task SameShapeStaysExclusiveUntilDispose()
	{
		var occupancy = new ShapeOccupancy();
		var first = await occupancy.EnterAsync(RuntimeShape.FullApiWorker);
		var second = occupancy.EnterAsync(RuntimeShape.FullApiWorker);
		try
		{
			second.IsCompleted.Should().BeFalse("the second set of this shape waits until the first disposes");
			occupancy.Peak.Should().Be(1);
		}
		finally
		{
			await first.DisposeAsync();
		}

		var hold = await second.WaitAsync(TimeSpan.FromSeconds(5));
		try
		{
			occupancy.Peak.Should().Be(1);
		}
		finally
		{
			await hold.DisposeAsync();
		}
	}

	[Fact]
	public async Task DifferentShapesOverlap()
	{
		var occupancy = new ShapeOccupancy();
		var first = await occupancy.EnterAsync(RuntimeShape.FullApiWorker);
		try
		{
			var second = await occupancy.EnterAsync(RuntimeShape.GatewayFull).WaitAsync(TimeSpan.FromSeconds(5));
			try
			{
				occupancy.Peak.Should().BeGreaterThan(1);
			}
			finally
			{
				await second.DisposeAsync();
			}
		}
		finally
		{
			await first.DisposeAsync();
		}
	}

	[Fact]
	public async Task ChildExportUsesDevelopmentUnavailableAndProductionTargets()
	{
		const string developmentUrl = "http://127.0.0.1:18080";
		var development = ShapeHostSet.CreateChildExportSettings(DestinationMode.ReceiverAvailable,
																 developmentUrl,
																 productionReceiver: null);
		development["OTEL_EXPORTER_OTLP_ENDPOINT"].Should().Be(developmentUrl);
		development["OTEL_EXPORTER_OTLP_PROTOCOL"].Should().Be("grpc");
		development["OTEL_EXPORTER_OTLP_HEADERS"].Should().BeNull();

		var unavailable = ShapeHostSet.CreateChildExportSettings(DestinationMode.ReceiverUnavailable,
																 developmentUrl,
																 productionReceiver: null);
		unavailable["OTEL_EXPORTER_OTLP_ENDPOINT"].Should().Be("http://localhost:4317");
		unavailable["OTEL_EXPORTER_OTLP_PROTOCOL"].Should().Be("grpc");
		unavailable["OTEL_EXPORTER_OTLP_HEADERS"].Should().BeNull();

		await using var production = await OtlpSignalReceiver.StartProductionAsync();
		var productionExport = ShapeHostSet.CreateChildExportSettings(DestinationMode.ProductionOverride,
																	  developmentReceiverUrl: null,
																	  production);
		productionExport["OTEL_EXPORTER_OTLP_ENDPOINT"].Should().Be(production.HttpEndpoint);
		productionExport["OTEL_EXPORTER_OTLP_PROTOCOL"].Should().Be("http/protobuf");
		productionExport["OTEL_EXPORTER_OTLP_HEADERS"].Should().Be("Authorization=Bearer runtime-shape-verify");
	}

	[Fact]
	public async Task ChildCopyDropsInheritedSignalEndpointsAndHeaders()
	{
		string[] signals = ["TRACES", "METRICS", "LOGS"];
		await using var production = await OtlpSignalReceiver.StartProductionAsync();
		foreach (var mode in new[] { DestinationMode.ReceiverAvailable, DestinationMode.ReceiverUnavailable, DestinationMode.ProductionOverride })
		{
			var child = new Dictionary<string, string?>(StringComparer.Ordinal)
						{
							["OTEL_EXPORTER_OTLP_HEADERS"] = "Authorization=Bearer inherited"
						};
			foreach (var signal in signals)
			{
				child[$"OTEL_EXPORTER_OTLP_{signal}_ENDPOINT"] = $"http://inherited/{signal.ToLowerInvariant()}";
				child[$"OTEL_EXPORTER_OTLP_{signal}_PROTOCOL"] = "grpc";
			}

			var export = ShapeHostSet.CreateChildExportSettings(mode,
																mode == DestinationMode.ReceiverAvailable ? "http://127.0.0.1:18080" : null,
																mode == DestinationMode.ProductionOverride ? production : null);
			ProcessHost.CopyToChildEnvironment(child, export);

			foreach (var signal in signals)
			{
				child.Should().NotContainKey($"OTEL_EXPORTER_OTLP_{signal}_ENDPOINT");
				child.Should().NotContainKey($"OTEL_EXPORTER_OTLP_{signal}_PROTOCOL");
			}

			if (mode == DestinationMode.ProductionOverride)
				child["OTEL_EXPORTER_OTLP_HEADERS"].Should().Be("Authorization=Bearer runtime-shape-verify");
			else
				child.Should().NotContainKey("OTEL_EXPORTER_OTLP_HEADERS");
		}
	}

	[Fact]
	public void PeakOfOneFailsTheRun()
	{
		var one = () => RuntimeSuiteLease.RequireOverlappingHostSets(1);
		one.Should().Throw<XunitException>();
		var none = () => RuntimeSuiteLease.RequireOverlappingHostSets(0);
		none.Should().Throw<XunitException>();
		var overlapping = () => RuntimeSuiteLease.RequireOverlappingHostSets(2);
		overlapping.Should().NotThrow();
	}

	[Fact]
	public void ParentEnvironmentDoesNotReceiveOtel()
	{
		string[] keys =
		[
			"ASPNETCORE_ENVIRONMENT",
			"DOTNET_ENVIRONMENT",
			"ConnectionStrings__AppDbContext",
			"OTEL_EXPORTER_OTLP_ENDPOINT",
			"OTEL_EXPORTER_OTLP_PROTOCOL",
			"OTEL_EXPORTER_OTLP_HEADERS"
		];
		var before = new Dictionary<string, string?>(StringComparer.Ordinal);
		foreach (var key in keys)
			before[key] = Environment.GetEnvironmentVariable(key);

		var child = new Dictionary<string, string?>(StringComparer.Ordinal);
		ProcessHost.CopyToChildEnvironment(child,
										   new Dictionary<string, string?>
										   {
											   ["ConnectionStrings:AppDbContext"] = "Server=overlap-guard",
											   ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:18081",
											   ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "grpc",
											   ["OTEL_EXPORTER_OTLP_HEADERS"] = "Authorization=Bearer runtime-shape-verify"
										   });
		child["ConnectionStrings__AppDbContext"].Should().Be("Server=overlap-guard");
		foreach (var key in keys)
			Environment.GetEnvironmentVariable(key).Should().Be(before[key]);
	}
}
