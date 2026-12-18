using System.IO.Compression;
using SIL.Transcriber.Utility;

namespace SIL.Transcriber.Services
{
    public partial class OfflineDataService
    {
        private const int ReferenceTextBatchSize = 6;
        //a batch may run this long past the bail time, like a media batch
        private const int ReferenceTextBatchSeconds = 8;

        private async Task<string?> ReferenceTextChapterOrNull(string id, string book, int chapter, CancellationToken ct)
        {
            try
            {
                return await HelloAOService.FetchChapterAsync(id, book, chapter.ToString(), ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                //left out: the app loads it when online
                Logger.LogWarning("Reference Text {Id} {Book} {Chapter} not exported: {Message}", id, book, chapter, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Adds the chapters not yet in the archive, a batch at a time. False when time ran out first;
        /// the next call carries on from the chapters already added. Each call adds at least one batch.
        /// </summary>
        private bool AddReferenceTextChapters(
            ZipArchive zipArchive,
            List<(string Id, string Book, int Chapter)> chapters,
            DateTime dtBail
        )
        {
            bool first = true;
            foreach ((string Id, string Book, int Chapter)[] batch in chapters
                .Where(c => zipArchive.GetEntry(ReferenceTextChapters.EntryName(c.Id, c.Book, c.Chapter)) == null)
                .Chunk(ReferenceTextBatchSize))
            {
                if (!first && DateTime.Now > dtBail)
                    return false;
                first = false;
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(ReferenceTextBatchSeconds));
                string?[] bodies = Task.WhenAll(batch.Select(c => ReferenceTextChapterOrNull(c.Id, c.Book, c.Chapter, cts.Token))).Result;
                for (int i = 0; i < batch.Length; i++)
                {
                    if (bodies[i] is string body)
                        WriteEntry(
                            zipArchive.CreateEntry(ReferenceTextChapters.EntryName(batch[i].Id, batch[i].Book, batch[i].Chapter), CompressionLevel.Optimal),
                            body);
                }
            }
            return true;
        }
    }
}
