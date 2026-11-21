using Monaco.Eng.RuntimeShapeVerification.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using Xunit;

namespace Monaco.Eng.RuntimeShapeVerification.Fixtures;

[ExcludeFromCodeCoverage]
public sealed class RuntimeSuiteLease : IAsyncLifetime
{
	private static readonly SemaphoreSlim Gate = new(1, 1);
	private static int _holders;
	private static ShapeHiveFixture? _shapes;
	private static InfrastructureFixture? _infra;
	private bool _acquired;

	internal static void RequireOverlappingHostSets(int peak)
	{
		if (peak <= 1)
			Assert.Fail($"More than one runtime host set must be up during the run. Peak was {peak}.");
	}

	public ShapeHiveFixture Shapes =>
		_shapes ?? throw new InvalidOperationException("The runtime suite lease has not started.");

	public InfrastructureFixture Infrastructure =>
		_infra ?? throw new InvalidOperationException("The runtime suite lease has not started.");

	public async Task InitializeAsync()
	{
		await Gate.WaitAsync();
		try
		{
			if (_holders == 0)
			{
				ShapeHiveFixture? shapes = null;
				InfrastructureFixture? infra = null;
				try
				{
					shapes = new ShapeHiveFixture();
					infra = new InfrastructureFixture();
					await shapes.InitializeAsync();
					await infra.InitializeAsync();
					// One sweep before any host set starts. Later receivers must not delete each other.
					OrphanHostKiller.KillRuntimeShapeHosts();
					await OtlpSignalReceiver.EnsureDevelopmentPortFreeAsync();
					_shapes = shapes;
					_infra = infra;
				}
				catch
				{
					if (shapes is not null)
						await shapes.DisposeAsync();

					if (infra is not null)
						await infra.DisposeAsync();

					_shapes = null;
					_infra = null;
					throw;
				}
			}

			_holders++;
			_acquired = true;
		}
		finally
		{
			Gate.Release();
		}
	}

	public async Task DisposeAsync()
	{
		await Gate.WaitAsync();
		try
		{
			if (!_acquired)
				return;

			_acquired = false;
			_holders--;
			if (_holders > 0)
				return;

			var peak = ShapeHostSet.PeakActiveSets;
			var shapes = _shapes;
			var infra = _infra;
			_shapes = null;
			_infra = null;
			Exception? shapesFailure = null;
			Exception? infraFailure = null;
			if (shapes is not null)
			{
				try
				{
					await shapes.DisposeAsync();
				}
				catch (Exception ex)
				{
					shapesFailure = ex;
				}
			}

			if (infra is not null)
			{
				try
				{
					await infra.DisposeAsync();
				}
				catch (Exception ex)
				{
					infraFailure = ex;
				}
			}

			RequireOverlappingHostSets(peak);

			if (shapesFailure is not null && infraFailure is not null)
				throw new AggregateException(shapesFailure, infraFailure);
			if (shapesFailure is not null)
				throw shapesFailure;
			if (infraFailure is not null)
				throw infraFailure;
		}
		finally
		{
			Gate.Release();
		}
	}
}
