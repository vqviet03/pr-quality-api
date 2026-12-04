using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using PrQuality.Runner;

namespace PrQuality.Tests;

public sealed class ComputeVmProfileTests
{
    [Theory]
    [InlineData("10", false, false, false, true)]
    [InlineData("40", false, false, false, true)]
    [InlineData("200", false, false, false, false)]
    [InlineData("10", true, false, false, false)]
    [InlineData("10", false, true, false, false)]
    [InlineData("10", false, false, true, false)]
    public void Requires_a_private_vm_with_a_retained_disk_of_at_most_100_gb(string size, bool autoDelete, bool publicIp, bool serviceAccount, bool allowed)
    {
        var properties = JsonNode.Parse("""{"disks":[{"boot":true,"initializeParams":{}}],"networkInterfaces":[{}]}""")!;
        properties["disks"]![0]!["initializeParams"]!["diskSizeGb"] = size;
        properties["disks"]![0]!["autoDelete"] = autoDelete;
        if (publicIp) properties["networkInterfaces"]![0]!["accessConfigs"] = new JsonArray(new JsonObject());
        if (serviceAccount) properties["serviceAccounts"] = new JsonArray(new JsonObject());

        if (allowed) ComputeVm.ValidateTemplate(properties);
        else Assert.Throws<InvalidOperationException>(() => ComputeVm.ValidateTemplate(properties));
    }

    [Theory]
    [InlineData("prq-runner-vm@p.iam.gserviceaccount.com", true, true)]
    [InlineData("other@p.iam.gserviceaccount.com", true, false)]
    [InlineData(null, true, true)]
    public void A_Spot_runner_may_carry_only_its_own_account(string? email, bool externalIp, bool allowed)
    {
        var vm = JsonNode.Parse("""{"networkInterfaces":[{"accessConfigs":[{}]}]}""")!;
        if (email is not null) vm["serviceAccounts"] = new JsonArray(new JsonObject { ["email"] = email });
        void Check() => ComputeVm.ValidateNetworkAndIdentity(vm, "prq-runner-vm@p.iam.gserviceaccount.com", externalIp);
        if (allowed) Check(); else Assert.Throws<InvalidOperationException>(Check);
    }

    [Fact]
    public void An_external_address_needs_to_be_allowed()
    {
        var vm = JsonNode.Parse("""{"networkInterfaces":[{"accessConfigs":[{}]}]}""")!;
        Assert.Throws<InvalidOperationException>(() => ComputeVm.ValidateNetworkAndIdentity(vm));
        ComputeVm.ValidateNetworkAndIdentity(vm, externalIp: true);
    }

    [Theory]
    [InlineData("http://10.138.0.5:8080", true)]
    [InlineData("http://172.20.1.1:8080", true)]
    [InlineData("http://192.168.1.2", true)]
    [InlineData("http://172.32.0.1", false)]
    [InlineData("http://8.8.8.8", false)]
    [InlineData("http://runner.example.com", false)]
    public void Plain_http_only_to_a_private_address(string url, bool ok) =>
        Assert.Equal(ok, HybridRunner.IsPrivate(new Uri(url)));

    [Theory]
    [InlineData(null, 15)]
    [InlineData(0, 0)]
    [InlineData(5, 5)]
    [InlineData(500, 60)]
    public async Task The_owner_decides_how_long_the_VM_stays_on_after_its_last_workspace(int? setting, int expectedMinutes)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runner:Remote:Url"] = "https://runner.example.com", ["Runner:Vm:Url"] = "http://10.138.0.9:8080",
            ["Runner:Vm:Token"] = new string('t', 32), ["Runner:Vm:IdleMinutes"] = "15",
            ["Runner:Vm:Project"] = "project", ["Runner:Vm:Zone"] = "zone", ["Runner:Vm:Instance"] = "prq-runner-vm",
        }).Build();
        using var vm = new ComputeVm(config, new FakeCompute());
        var runner = new HybridRunner(config, Microsoft.Extensions.Logging.Abstractions.NullLogger<RemoteRunner>.Instance,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HybridRunner>.Instance, vm, new FixedSettings(setting));
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), await runner.IdleAsync(default));
        Assert.Equal(TimeSpan.FromMinutes(15), runner.DefaultIdle);
    }

    private sealed class FixedSettings(int? minutes) : IRunnerVmSettings
    {
        public Task<int?> IdleMinutesAsync(CancellationToken ct) => Task.FromResult(minutes);
    }

    [Fact]
    public async Task Creates_a_VM_once_reuses_its_disk_and_caps_resize_at_the_limit()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runner:Vm:Project"] = "project", ["Runner:Vm:Zone"] = "zone",
            ["Runner:Vm:Instance"] = "prq-vm", ["Runner:Vm:Template"] = "runner", ["Runner:Vm:MaxDiskGb"] = "40",
        }).Build();
        var api = new FakeCompute();
        using var vm = new ComputeVm(config, api);

        await vm.StartAsync(default);
        Assert.True(await vm.StopAsync(default));
        await vm.StartAsync(default);
        Assert.Equal(1, api.Creates);
        Assert.Equal(1, api.Starts);
        Assert.True(await vm.GrowAsync(default));
        await vm.StartAsync(default);
        Assert.True(await vm.GrowAsync(default));
        await vm.StartAsync(default);
        Assert.False(await vm.GrowAsync(default));
        Assert.Equal([30, 40], api.Resizes);
        Assert.Equal(1, api.Creates);
    }

    private sealed class FakeCompute : HttpMessageHandler
    {
        private string? status;
        private int size = 10;
        public int Creates { get; private set; }
        public int Starts { get; private set; }
        public List<int> Resizes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "metadata.google.internal") return Json(new { access_token = "fake-token" });
            var path = uri.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/instances/prq-vm"))
            {
                if (status is null) return new(HttpStatusCode.NotFound);
                return Json(new
                {
                    status, labels = new Dictionary<string, string> { ["prq-runner"] = "managed" },
                    disks = new[] { new { boot = true, autoDelete = false, diskSizeGb = size.ToString(), source = "zones/zone/disks/boot" } },
                    networkInterfaces = new[] { new { network = "private" } },
                });
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/instanceTemplates/runner"))
                return Json(new
                {
                    properties = new
                    {
                        disks = new[] { new { boot = true, autoDelete = false, initializeParams = new { diskSizeGb = "10" } } },
                        networkInterfaces = new[] { new { network = "private" } },
                    },
                });
            if (request.Method == HttpMethod.Get && path.EndsWith("/disks/boot"))
                return Json(new { sizeGb = size.ToString() });
            if (request.Method != HttpMethod.Post) throw new InvalidOperationException(path);
            if (path.EndsWith("/instances")) { Creates++; status = "RUNNING"; }
            else if (path.EndsWith("/start")) { Starts++; status = "RUNNING"; }
            else if (path.EndsWith("/stop")) { status = "TERMINATED"; }
            else if (path.EndsWith("/resize"))
            {
                Assert.Equal("TERMINATED", status);
                var body = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
                size = int.Parse(body!["sizeGb"]!.ToString());
                Resizes.Add(size);
            }
            else throw new InvalidOperationException(path);
            return Json(new { name = "done", status = "DONE" });
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
