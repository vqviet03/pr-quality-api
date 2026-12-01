using PrQuality.Fixes;
using PrQuality.Review;
using Xunit;

namespace PrQuality.Tests;

public class CostSavingTests
{
    [Theory]
    [InlineData("package-lock.json", true)]
    [InlineData("apps/shell/package-lock.json", true)]
    [InlineData("go.sum", true)]
    [InlineData("public/app.min.js", true)]
    [InlineData("assets/logo.PNG", true)]
    [InlineData("dist/index.js", true)]
    [InlineData("web/node_modules/x/index.js", true)]
    [InlineData("src/app.ts", false)]
    [InlineData("src/distance.ts", false)]
    [InlineData("docs/build-notes.md", false)]
    public void Noise_files_are_not_fetched_for_review(string path, bool noise) => Assert.Equal(noise, ReviewNoise.IsNoise(path));

    [Fact]
    public void Edits_replace_text_that_occurs_once()
    {
        var after = FixService.ApplyEdits("a\nb\nc\n", new FixChange("f.txt", null, [new FixEdit("b", "B"), new FixEdit("c\n", "C\n")]));
        Assert.Equal("a\nB\nC\n", after);
    }

    [Theory]
    [InlineData("x\nx\n", "x")]       // occurs twice
    [InlineData("x\ny\n", "z")]       // not found
    [InlineData("x\ny\n", "")]        // empty
    public void Edits_that_do_not_match_exactly_once_are_not_applied(string current, string find) =>
        Assert.Null(FixService.ApplyEdits(current, new FixChange("f.txt", null, [new FixEdit(find, "q")])));

    [Fact]
    public void Whole_file_is_used_for_a_new_file_and_edits_need_an_existing_file()
    {
        Assert.Equal("new", FixService.ApplyEdits(null, new FixChange("n.txt", "new", null)));
        Assert.Null(FixService.ApplyEdits(null, new FixChange("n.txt", null, [new FixEdit("a", "b")])));
    }
}
