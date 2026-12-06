using System.Text.Json;
using PrQuality.Execution;

namespace PrQuality.Tests;

public sealed class VisualRetryTests
{
    [Fact]
    public void Requires_explicit_confirmation_of_the_image_and_allows_retry_without_an_image()
    {
        Assert.Contains(VisualEvidenceInspector.Check(new("ready", 1, "Caption", []), 1), e => e.StartsWith("shows:"));
        Assert.Empty(VisualEvidenceInspector.Check(new("unusable", null, "Wrong page", [], false,
            new("Open skills", Click: "[data-testid=skills]")), 0));
    }

    [Fact]
    public void A_retry_must_name_a_reason_and_a_safe_adjustment()
    {
        Assert.True(VisualEvidenceInspector.Usable(new VisualRetry("Trang đang ở danh sách, cần mở form", Route: "/exercises/new")));
        Assert.True(VisualEvidenceInspector.Usable(new VisualRetry("Dữ liệu chưa tải xong", WaitMs: 1500)));
        Assert.False(VisualEvidenceInspector.Usable(new VisualRetry("Không có điều chỉnh")));
        Assert.False(VisualEvidenceInspector.Usable(new VisualRetry("Sang trang khác", Route: "//evil.example/")));
        Assert.False(VisualEvidenceInspector.Usable(new VisualRetry("Sang trang khác", Route: "https://evil.example/")));
        Assert.False(VisualEvidenceInspector.Usable(new VisualRetry("Chờ quá lâu", WaitMs: 60_000)));
        Assert.False(VisualEvidenceInspector.Usable(new VisualRetry("", Click: "#open")));

        var bad = new VisualAnswer("unusable", null, "Ảnh là màn hình đăng nhập.", [], false, new VisualRetry("x", Route: "evil"));
        Assert.Contains(VisualEvidenceInspector.Check(bad, 1), e => e.StartsWith("retry:"));
        var good = new VisualAnswer("unusable", null, "Ảnh là màn hình đăng nhập.", [], false, new VisualRetry("Bấm nút mở form", Click: "[data-testid=add]"));
        Assert.Empty(VisualEvidenceInspector.Check(good, 1));
    }

    [Fact]
    public void The_next_capture_keeps_the_test_steps_and_appends_the_click_and_wait()
    {
        var steps = JsonSerializer.SerializeToElement(new[] { new { action = "fill", selector = "#title", value = "A", name = "Nhập tên" } });
        var next = VisualEvidenceInspector.Adjust(steps, new VisualRetry("Mở hộp thoại", Click: "#open", WaitMs: 500))!.Value;
        var actions = next.EnumerateArray().Select(s => s.GetProperty("action").GetString()).ToList();
        Assert.Equal(["fill", "click", "wait"], actions);
        Assert.Equal("#open", next[1].GetProperty("selector").GetString());
        Assert.Equal(500, next[2].GetProperty("ms").GetInt32());
        Assert.Null(VisualEvidenceInspector.Adjust(null, new VisualRetry("Đổi trang", Route: "/a")));
    }
}
