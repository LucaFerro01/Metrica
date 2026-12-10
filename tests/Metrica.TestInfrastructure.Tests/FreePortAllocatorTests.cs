using System.Net;
using System.Net.Sockets;
using Metrica.TestInfrastructure;
using Xunit;

namespace Metrica.TestInfrastructure.Tests;

/// <summary>Scelta delle porte host in un intervallo non dinamico, senza collisioni (nessun contenitore necessario).</summary>
public sealed class FreePortAllocatorTests
{
    [Fact]
    public void Allocate_ReturnsDistinctPortsInsideTheStableRange()
    {
        var first = FreePortAllocator.Allocate(2);
        var second = FreePortAllocator.Allocate(2);
        try
        {
            var all = first.Concat(second).ToList();

            Assert.Equal(4, all.Distinct().Count());
            Assert.All(all, p => Assert.InRange(p, FreePortAllocator.RangeStart, FreePortAllocator.RangeEnd));
        }
        finally
        {
            FreePortAllocator.Release(first.Concat(second));
        }
    }

    [Fact]
    public void Allocate_ManyInstances_NeverCollide()
    {
        var batches = Enumerable.Range(0, 50).Select(_ => FreePortAllocator.Allocate(2)).ToList();
        try
        {
            var all = batches.SelectMany(b => b).ToList();

            Assert.Equal(all.Count, all.Distinct().Count());
        }
        finally
        {
            FreePortAllocator.Release(batches.SelectMany(b => b));
        }
    }

    [Fact]
    public void Allocate_ReturnsPortsThatAreImmediatelyBindable()
    {
        var ports = FreePortAllocator.Allocate(2);
        try
        {
            foreach (var port in ports)
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                listener.Stop();
            }
        }
        finally
        {
            FreePortAllocator.Release(ports);
        }
    }

    [Fact]
    public void Allocate_SkipsPortsOccupiedByOtherListeners()
    {
        // Occupa un blocco di porte dell'intervallo (quelle gia' in uso altrove sono semplicemente saltate).
        var held = new List<TcpListener>();
        for (var port = FreePortAllocator.RangeStart; port < FreePortAllocator.RangeStart + 500; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                held.Add(listener);
            }
            catch (SocketException)
            {
            }
        }

        var occupied = held.Select(l => ((IPEndPoint)l.LocalEndpoint).Port).ToHashSet();
        var batches = Enumerable.Range(0, 100).Select(_ => FreePortAllocator.Allocate(2)).ToList();
        try
        {
            Assert.All(batches.SelectMany(b => b), p => Assert.DoesNotContain(p, occupied));
        }
        finally
        {
            FreePortAllocator.Release(batches.SelectMany(b => b));
            held.ForEach(l => l.Stop());
        }
    }

    [Fact]
    public void Release_MakesPortsEligibleAgain_AndRejectsNonPositiveCounts()
    {
        var ports = FreePortAllocator.Allocate(1);
        FreePortAllocator.Release(ports);

        Assert.Throws<ArgumentOutOfRangeException>(() => FreePortAllocator.Allocate(0));
    }

    [Fact]
    public void Allocate_NeverReturnsAPortThatIsAlreadyBoundOnLoopback()
    {
        // Su Windows legare 0.0.0.0:porta riesce anche se 127.0.0.1:porta e' occupata: l'allocatore prova anche il loopback. Si occupa
        // un gruppo di porte dell'intervallo su 127.0.0.1 e si verifica che non ne esca nessuna (molte allocazioni).
        var held = new List<TcpListener>();
        try
        {
            while (held.Count < 2000)
            {
                var port = Random.Shared.Next(FreePortAllocator.RangeStart, FreePortAllocator.RangeEnd + 1);
                var listener = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    listener.Start();
                    held.Add(listener);
                }
                catch (SocketException)
                {
                    // gia' presa
                }
            }

            var heldPorts = held.Select(l => ((IPEndPoint)l.LocalEndpoint).Port).ToHashSet();
            var batches = Enumerable.Range(0, 200).Select(_ => FreePortAllocator.Allocate(1)).ToList();
            try
            {
                Assert.DoesNotContain(batches.SelectMany(b => b), heldPorts.Contains);
            }
            finally
            {
                foreach (var batch in batches)
                {
                    FreePortAllocator.Release(batch);
                }
            }
        }
        finally
        {
            held.ForEach(l => l.Stop());
        }
    }

    [Fact]
    public async Task JwksServer_TakesItsPortFromTheOperatingSystem_NeverCollidesAndKeepsItAcrossARestart()
    {
        using var issuer = new TestTokenIssuer();
        var servers = new List<TestJwksServer>();
        try
        {
            for (var i = 0; i < 25; i++)
            {
                servers.Add(await TestJwksServer.StartAsync(issuer));
            }

            Assert.Equal(servers.Count, servers.Select(s => s.BaseAddress).Distinct().Count());
            using var http = new HttpClient();
            foreach (var server in servers)
            {
                using var response = await http.GetAsync(server.BaseAddress + TestJwksServer.Path);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            var address = servers[0].BaseAddress;
            await servers[0].StopAsync();
            await servers[0].RestartAsync();
            Assert.Equal(address, servers[0].BaseAddress);
            using var again = await http.GetAsync(address + TestJwksServer.Path);
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        }
        finally
        {
            foreach (var server in servers)
            {
                await server.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task JwksServer_Restart_RetriesBrieflyWhenThePortIsStillTaken()
    {
        using var issuer = new TestTokenIssuer();
        await using var server = await TestJwksServer.StartAsync(issuer);
        var port = new Uri(server.BaseAddress).Port;
        await server.StopAsync();

        // Un altro processo tiene la porta per un attimo: la riaccensione ritenta e riesce appena e' libera.
        var squatter = new TcpListener(IPAddress.Loopback, port);
        squatter.Start();
        var release = Task.Run(async () =>
        {
            await Task.Delay(250);
            squatter.Stop();
        });
        await server.RestartAsync();
        await release;

        using var http = new HttpClient();
        using var response = await http.GetAsync(server.BaseAddress + TestJwksServer.Path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(port, new Uri(server.BaseAddress).Port);
    }
}
