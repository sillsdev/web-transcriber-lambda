using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SIL.Transcriber.Utility;

/// <summary>
/// The Reference Text chapters a project's passages read, named as the app keeps them in its offline
/// data folder (referencetext/{id}/{BOOK}/{chapter}.simple.json), so a .ptf reads them offline.
/// Reference parsing follows the app's parseRef and planPassage (web/src/crud/passage.ts).
/// </summary>
public static partial class ReferenceTextChapters
{
    public const string Folder = "referencetext/";

    [GeneratedRegex(@"^\s*(\d+)")]
    private static partial Regex LeadingNumber();

    //checked before they become zip entry names
    [GeneratedRegex(@"^[A-Za-z0-9_-]+$")]
    private static partial Regex TranslationId();

    [GeneratedRegex(@"^[A-Z0-9]{3}$")]
    private static partial Regex UsfmBook();

    private static int Number(string text)
    {
        Match m = LeadingNumber().Match(text);
        return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : 0;
    }

    private static (int Chapter, int Verse) Part(string part)
    {
        int colon = part.IndexOf(':');
        return colon > 0 ? (Number(part[..colon]), Number(part[(colon + 1)..])) : (0, Number(part));
    }

    /// <summary>The chapters a reference such as 3:16, 3:16-18 or 3:16-4:2 spans; none without chapter:verse.</summary>
    public static IEnumerable<int> Chapters(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return [];
        int dash = reference.IndexOf('-');
        (int startChapter, int startVerse) = Part(dash > 0 ? reference[..dash] : reference);
        if (startChapter == 0 || startVerse == 0)
            return [];
        int endChapter = dash > 0 ? Part(reference[(dash + 1)..]).Chapter : 0;
        if (endChapter == 0)
            endChapter = startChapter;
        return Enumerable.Range(startChapter, Math.Max(0, endChapter - startChapter + 1));
    }

    /// <summary>The project's Reference Texts (defaultParams.referenceTexts) as translation id and USFM books.</summary>
    public static List<(string Id, HashSet<string> Books)> ReferenceTexts(string? defaultParams)
    {
        try
        {
            JToken? value = string.IsNullOrEmpty(defaultParams) ? null : JObject.Parse(defaultParams)["referenceTexts"];
            //an older setParam stored it as a JSON string, sometimes twice encoded
            for (int i = 0; i < 2 && value?.Type == JTokenType.String; i++)
                value = JToken.Parse(value.Value<string>() ?? "");
            return value is JArray list
                ? [.. list.OfType<JObject>()
                    .Select(t => (Id: t.Value<string>("id") ?? "", Books: t.Value<string>("books") ?? ""))
                    .Where(t => TranslationId().IsMatch(t.Id))
                    .Select(t => (t.Id, new HashSet<string>(t.Books.Split(' ', StringSplitOptions.RemoveEmptyEntries))))]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The (translation id, book, chapter) the passages read from the project's Reference Texts, each once.</summary>
    public static List<(string Id, string Book, int Chapter)> Files(
        string? defaultParams,
        IEnumerable<(string? Book, string? Reference)> passages
    )
    {
        List<(string Id, HashSet<string> Books)> texts = ReferenceTexts(defaultParams);
        List<(string? Book, string? Reference)> list = [.. passages];
        return [.. texts
            .SelectMany(t => list
                .Where(p => p.Book != null && UsfmBook().IsMatch(p.Book) && t.Books.Contains(p.Book))
                .SelectMany(p => Chapters(p.Reference).Select(c => (t.Id, Book: p.Book!, Chapter: c))))
            .Distinct()];
    }

    public static string EntryName(string id, string book, int chapter) =>
        $"{Folder}{id}/{book}/{chapter}.simple.json";
}
