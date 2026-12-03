using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace PrQuality.Tests;

/// <summary>People mark how far a finding has been dealt with; resolved and ignored ones leave the default list.</summary>
public sealed class FindingStatusTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static List<JsonElement> Items(JsonElement d) => d.GetProperty("items").EnumerateArray().ToList();

    [Fact]
    public async Task Ignoring_needs_a_reason_hides_the_finding_from_the_unresolved_list_and_is_kept_in_its_history()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var all = await owner.GetData($"/v1/pulls/{prId}/findings?status=all");
        var items = Items(all);
        Assert.True(items.Count >= 2);
        var first = items[0];
        var id = first.GetProperty("id").GetString();
        var code = first.GetProperty("code").GetString();

        // No reason: refused, with the reasons a person can pick.
        var refused = await owner.PatchAsJsonAsync($"/v1/findings/{id}", new { status = "ignored" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("ignore_reason_required", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PatchAsJsonAsync($"/v1/findings/{id}", new { status = "later" })).StatusCode);

        Assert.True((await owner.PatchAsJsonAsync($"/v1/findings/{id}", new { status = "ignored", reason = "accepted_risk", note = "Chỉ ảnh hưởng môi trường dev." })).IsSuccessStatusCode);
        var unresolved = await owner.GetData($"/v1/pulls/{prId}/findings?status=unresolved");
        Assert.DoesNotContain(Items(unresolved), x => x.GetProperty("code").GetString() == code);
        Assert.Equal(items.Count - 1, unresolved.GetProperty("counts").GetProperty("unresolved").GetInt32());
        Assert.Equal(1, unresolved.GetProperty("counts").GetProperty("byStatus").GetProperty("ignored").GetInt32());
        var ignored = Items(await owner.GetData($"/v1/pulls/{prId}/findings?status=ignored")).Single();
        Assert.Equal("accepted_risk", ignored.GetProperty("ignoreReason").GetString());
        Assert.Equal("Chỉ ảnh hưởng môi trường dev.", ignored.GetProperty("statusNote").GetString());
        Assert.Contains(Items(await owner.GetData($"/v1/pulls/{prId}/findings?status=all")), x => x.GetProperty("code").GetString() == code);

        // Reopened: back in the list; both changes are in the history, newest first, with who made them.
        Assert.True((await owner.PatchAsJsonAsync($"/v1/findings/{id}", new { status = "open" })).IsSuccessStatusCode);
        var history = (await owner.GetData($"/v1/findings/{id}/history")).EnumerateArray().ToList();
        Assert.Equal(["open", "ignored"], history.Select(h => h.GetProperty("to").GetString()));
        Assert.Equal("accepted_risk", history[1].GetProperty("reason").GetString());
        Assert.False(string.IsNullOrEmpty(history[1].GetProperty("byName").GetString()));
    }

    [Fact]
    public async Task Several_findings_change_status_at_once()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var codes = Items(await owner.GetData($"/v1/pulls/{prId}/findings?status=all")).Select(x => x.GetProperty("code").GetString()!).Take(2).ToList();
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync($"/v1/pulls/{prId}/findings/status", new { codes, status = "ignored" })).StatusCode);
        var res = await (await owner.Post($"/v1/pulls/{prId}/findings/status", new { codes, status = "acknowledged" })).Data();
        Assert.Equal(codes.Order(), res.GetProperty("codes").EnumerateArray().Select(c => c.GetString()!).Order());
        var acknowledged = Items(await owner.GetData($"/v1/pulls/{prId}/findings?status=acknowledged"));
        Assert.Equal(codes.Order(), acknowledged.Select(x => x.GetProperty("code").GetString()!).Order());
        // Acknowledged is still unresolved.
        var unresolved = Items(await owner.GetData($"/v1/pulls/{prId}/findings?status=unresolved"));
        Assert.All(codes, c => Assert.Contains(unresolved, x => x.GetProperty("code").GetString() == c));
        // Put back for the other tests of the class.
        await owner.Post($"/v1/pulls/{prId}/findings/status", new { codes, status = "open" });
    }
}
