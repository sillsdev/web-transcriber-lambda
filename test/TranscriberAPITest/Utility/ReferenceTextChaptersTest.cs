using Newtonsoft.Json;
using SIL.Transcriber.Utility;
using Xunit;

namespace TranscriberAPI.Tests.Utility;

public class ReferenceTextChaptersTest
{
    private static string Params(object referenceTexts) =>
        JsonConvert.SerializeObject(new { book = "B04", referenceTexts });

    private static readonly object Bsb = new { id = "BSB", books = "JHN LUK" };
    private static readonly object T4t = new { id = "eng_t4t", books = "JHN" };

    [Theory]
    [InlineData("3:16", new[] { 3 })]
    [InlineData("3:16-18", new[] { 3 })]
    [InlineData("3:16a-18b", new[] { 3 })]
    [InlineData("3:16-5:2", new[] { 3, 4, 5 })]
    [InlineData("3", new int[0])]
    [InlineData("2-4", new int[0])]
    [InlineData("", new int[0])]
    [InlineData(null, new int[0])]
    [InlineData("5:1-3:2", new int[0])]
    public void Chapters_follow_the_app(string? reference, int[] expected)
    {
        Assert.Equal(expected, ReferenceTextChapters.Chapters(reference));
    }

    [Fact]
    public void ReferenceTexts_reads_a_list_or_an_encoded_one()
    {
        string list = JsonConvert.SerializeObject(new[] { Bsb });
        Assert.Equal("BSB", Assert.Single(ReferenceTextChapters.ReferenceTexts(Params(new[] { Bsb }))).Id);
        Assert.Single(ReferenceTextChapters.ReferenceTexts(Params(list)));
        Assert.Single(ReferenceTextChapters.ReferenceTexts(Params(JsonConvert.SerializeObject(list))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"book\":\"B04\"}")]
    public void ReferenceTexts_is_empty_without_any(string? defaultParams)
    {
        Assert.Empty(ReferenceTextChapters.ReferenceTexts(defaultParams));
    }

    [Fact]
    public void ReferenceTexts_skips_an_id_unsafe_for_a_path()
    {
        Assert.Empty(ReferenceTextChapters.ReferenceTexts(Params(new[] { new { id = "../x", books = "JHN" } })));
    }

    [Fact]
    public void Files_lists_each_chapter_once_for_texts_with_the_book()
    {
        var files = ReferenceTextChapters.Files(
            Params(new[] { Bsb, T4t }),
            [("JHN", "3:1-8"), ("JHN", "3:9-4:2"), ("LUK", "2:1"), ("JHN", "3"), (null, "1:1")]
        );
        Assert.Equal(
            [("BSB", "JHN", 3), ("BSB", "JHN", 4), ("BSB", "LUK", 2), ("eng_t4t", "JHN", 3), ("eng_t4t", "JHN", 4)],
            files
        );
    }

    [Fact]
    public void EntryName_is_where_the_app_keeps_the_chapter()
    {
        Assert.Equal("referencetext/BSB/JHN/3.simple.json", ReferenceTextChapters.EntryName("BSB", "JHN", 3));
    }
}
