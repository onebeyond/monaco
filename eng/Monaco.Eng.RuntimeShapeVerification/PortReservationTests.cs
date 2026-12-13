using AwesomeAssertions;
using Monaco.Eng.RuntimeShapeVerification.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Monaco.Eng.RuntimeShapeVerification;

[ExcludeFromCodeCoverage]
public sealed class PortReservationTests
{
	[Fact]
	public void ReservationHoldsThePortUntilDispose()
	{
		var reservation = LoopbackPortReservation.Reserve();
		try
		{
			var bindWhileHeld = () => BindLoopback(reservation.Port);
			bindWhileHeld.Should().Throw<SocketException>();
			reservation.Dispose();
			var bindAfterRelease = () => BindLoopback(reservation.Port);
			bindAfterRelease.Should().NotThrow();
		}
		finally
		{
			reservation.Dispose();
		}
	}

	[Fact]
	public void SweepEnumeratorReturnsAProcessCommandLine()
	{
		var sawCommandLine = false;
		foreach (var (_, commandLine) in OrphanHostKiller.EnumerateProcessCommandLines())
			if (commandLine.Length > 0)
				sawCommandLine = true;

		sawCommandLine.Should().BeTrue();
	}

	private static void BindLoopback(int port)
	{
		var listener = new TcpListener(IPAddress.Loopback, port);
		try
		{
			listener.Start();
		}
		finally
		{
			try
			{
				listener.Stop();
			}
			catch (SocketException)
			{
			}
			catch (ObjectDisposedException)
			{
			}
		}
	}
}
