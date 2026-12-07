using System.Text.Json;
using PrQuality.Execution;
using PrQuality.Review;
using PrQuality.Runner;

namespace PrQuality.Tests;

/// <summary>
/// Each finding comes with the test cases that reproduce it (why, steps, expected, actual, evidence) and they can be run again;
/// interactions need a reason tied to the change; screens are captured on a desktop and on a phone.
/// </summary>
public sealed class TestCaseTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static JsonElement Steps(params object[] steps) => JsonSerializer.SerializeToElement(steps);

    [Fact]
    public void Interactions_need_a_reason_and_screens_are_captured_on_desktop_and_phone()
    {
        var rc = new RuntimeConfig { DefaultRoute = "/" };
        var click = Steps(new { action = "click", selector = "#save", name = "Lưu" }, new { action = "expectText", selector = "#msg", text = "Đã lưu", name = "Báo đã lưu" });
        var tests = new[]
        {
            new GeneratedTest("F-01", "Không lý do", "playwright", "/", [1280, 800], click, null, null, null, null, null, null, null, null),
            new GeneratedTest("F-01", "Có lý do", "playwright", "/", [1280, 800], click, null, null, null, null, null, null, null, null,
                Reason: "F-01: nút Lưu mới thêm trong PR", Expected: "Hiện thông báo Đã lưu"),
            new GeneratedTest(GeneratedTests.Page, "Trang chủ", "playwright", "/", [1280, 800], null, null, null, null, null, null, null, null, null),
        };
        var clean = GeneratedTests.Clean(tests, ["F-01", GeneratedTests.Page], rc, review: true);
        Assert.DoesNotContain(clean, g => g.Name.Contains("Không lý do"));
        var kept = Assert.Single(clean, g => g.Name.Contains("Có lý do"));
        Assert.Contains("\"reason\":\"F-01: nút Lưu mới thêm trong PR\"", kept.ConfigJson);
        Assert.Contains("\"expected\":\"Hiện thông báo Đã lưu\"", kept.ConfigJson);
        var screens = clean.Where(g => g.Code == GeneratedTests.Page).Select(g => JsonDocument.Parse(g.ConfigJson).RootElement.GetProperty("viewport")[0].GetInt32()).Order().ToList();
        Assert.Equal([390, 1280], screens);
    }

    [Fact]
    public async Task A_findings_test_cases_show_why_steps_expected_and_actual_and_can_be_run_again()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var findingId = await Flows.UiFinding(f, prId, null, new
        {
            route = "/exercises/new", viewport = new[] { 390, 844 }, reason = "F-01: thanh công cụ đổi trong PR", expected = "Nút Thêm nhóm nằm trọn trong màn hình",
            steps = new object[] { new { action = "expectVisibleInViewport", selector = "[data-testid=add-group]", name = "Nút Thêm nhóm không bị che" } },
        });
        var cases = (await owner.GetData($"/v1/findings/{findingId}/testcases")).GetProperty("items").EnumerateArray().ToList();
        var tc = cases.Single(x => x.GetProperty("reason").GetString() == "F-01: thanh công cụ đổi trong PR");
        Assert.Equal("F-01: thanh công cụ đổi trong PR", tc.GetProperty("reason").GetString());
        Assert.Equal("Nút Thêm nhóm nằm trọn trong màn hình", tc.GetProperty("expected").GetString());
        Assert.Equal("/exercises/new", tc.GetProperty("route").GetString());
        Assert.Equal(390, tc.GetProperty("viewport")[0].GetInt32());
        Assert.Equal("expectVisibleInViewport", tc.GetProperty("steps")[0].GetProperty("action").GetString());

        var rerun = await (await owner.Post($"/v1/findings/{findingId}/testcases/{tc.GetProperty("scenarioId").GetString()}/rerun")).Data();
        var runId = rerun.GetProperty("runId").GetString();
        var after = (await owner.GetData($"/v1/findings/{findingId}/testcases")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(cases.Count + 1, after.Count);
        Assert.Contains(after, x => x.GetProperty("runId").GetString() == runId);
    }
}
