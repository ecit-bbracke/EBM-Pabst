using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DocumentRagSystem.Core.Interfaces;
using DocumentRagSystem.Core.Models;
using DocumentRagSystem.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DocumentRagSystem.Infrastructure.VectorStores;

public class SqliteFtsStore : IFullTextSearchStore
{
    private static readonly ConcurrentDictionary<string, bool> _initializedDatabases = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _initLock = new();

    private readonly IDbContextFactory<DocumentDbContext> _contextFactory;
    private readonly ILogger<SqliteFtsStore>? _logger;

    public SqliteFtsStore(
        IDbContextFactory<DocumentDbContext> contextFactory,
        ILogger<SqliteFtsStore>? logger = null)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _logger = logger;
        EnsureFtsInitialized();
    }

    private void EnsureFtsInitialized()
    {
        string connStr;
        try
        {
            using var probe = _contextFactory.CreateDbContext();
            connStr = probe.Database.GetConnectionString() ?? "default";
        }
        catch
        {
            connStr = "default";
        }

        if (_initializedDatabases.ContainsKey(connStr)) return;

        lock (_initLock)
        {
            if (_initializedDatabases.ContainsKey(connStr)) return;

            try
            {
                using var context = _contextFactory.CreateDbContext();
                var conn = context.Database.GetDbConnection();
                conn.Open();

                using var cmd = conn.CreateCommand();

                // Check if ChunkFts already exists and whether it has the PageNumber column
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ChunkFts';";
                var tableCount = Convert.ToInt64(cmd.ExecuteScalar());
                bool tableExists = tableCount > 0;
                bool hasPageNumber = false;

                if (tableExists)
                {
                    cmd.CommandText = "PRAGMA table_info(\"ChunkFts\");";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        if (string.Equals(reader.GetString(1), "PageNumber", StringComparison.OrdinalIgnoreCase))
                        {
                            hasPageNumber = true;
                            break;
                        }
                    }
                }

                if (!tableExists)
                {
                    cmd.CommandText = @"
                        CREATE VIRTUAL TABLE IF NOT EXISTS ChunkFts USING fts5(
                            ChunkId UNINDEXED, 
                            DocumentId UNINDEXED, 
                            IndexNumber UNINDEXED,
                            FileName, 
                            FilePath UNINDEXED,
                            Text, 
                            ArticleId, 
                            SourceDocumentId,
                            PageNumber UNINDEXED,
                            tokenize='unicode61 remove_diacritics 2'
                        );";
                    cmd.ExecuteNonQuery();
                }
                else if (!hasPageNumber)
                {
                    _logger?.LogInformation("[SqliteFtsStore] Migrating ChunkFts table to add PageNumber column without data loss...");
                    using var tx = conn.BeginTransaction();
                    using var migCmd = conn.CreateCommand();
                    migCmd.Transaction = tx;

                    // 1. Rename existing table
                    migCmd.CommandText = "ALTER TABLE ChunkFts RENAME TO ChunkFts_old;";
                    migCmd.ExecuteNonQuery();

                    // 2. Create new virtual table with PageNumber
                    migCmd.CommandText = @"
                        CREATE VIRTUAL TABLE ChunkFts USING fts5(
                            ChunkId UNINDEXED, 
                            DocumentId UNINDEXED, 
                            IndexNumber UNINDEXED,
                            FileName, 
                            FilePath UNINDEXED,
                            Text, 
                            ArticleId, 
                            SourceDocumentId,
                            PageNumber UNINDEXED,
                            tokenize='unicode61 remove_diacritics 2'
                        );";
                    migCmd.ExecuteNonQuery();

                    // 3. Migrate all existing rows transactionally, populating PageNumber from IndexNumber + 1
                    migCmd.CommandText = @"
                        INSERT INTO ChunkFts(
                            ChunkId, DocumentId, IndexNumber, FileName, FilePath, Text, ArticleId, SourceDocumentId, PageNumber
                        )
                        SELECT 
                            ChunkId, DocumentId, IndexNumber, FileName, FilePath, Text, ArticleId, SourceDocumentId, (IndexNumber + 1)
                        FROM ChunkFts_old;";
                    migCmd.ExecuteNonQuery();

                    // 4. Drop backup table
                    migCmd.CommandText = "DROP TABLE ChunkFts_old;";
                    migCmd.ExecuteNonQuery();

                    tx.Commit();
                    _logger?.LogInformation("[SqliteFtsStore] Successfully migrated existing ChunkFts rows with PageNumber column.");
                }

                _initializedDatabases[connStr] = true;
                _logger?.LogInformation("[SqliteFtsStore] SQLite FTS5 ChunkFts virtual table initialized successfully.");
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "[SqliteFtsStore] Failed to initialize SQLite FTS5 table.");
            }
        }
    }

    public async Task AddChunksAsync(IEnumerable<DocumentChunk> chunks, CancellationToken cancellationToken = default)
    {
        if (chunks == null) return;
        var list = new List<DocumentChunk>(chunks);
        if (list.Count == 0) return;

        EnsureFtsInitialized();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Explicitly delete any prior chunks for these documents/chunks to prevent FTS5 duplication
        var docIds = list.Select(c => c.DocumentId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        if (docIds.Count > 0)
        {
            using var delDocCmd = connection.CreateCommand();
            delDocCmd.Transaction = transaction as System.Data.Common.DbTransaction;
            delDocCmd.CommandText = "DELETE FROM ChunkFts WHERE DocumentId = $delDocId;";
            var delDocParam = delDocCmd.CreateParameter();
            delDocParam.ParameterName = "$delDocId";
            delDocCmd.Parameters.Add(delDocParam);

            foreach (var docId in docIds)
            {
                delDocParam.Value = docId;
                await delDocCmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        else
        {
            using var delCmd = connection.CreateCommand();
            delCmd.Transaction = transaction as System.Data.Common.DbTransaction;
            delCmd.CommandText = "DELETE FROM ChunkFts WHERE ChunkId = $delChunkId;";
            var delParam = delCmd.CreateParameter();
            delParam.ParameterName = "$delChunkId";
            delCmd.Parameters.Add(delParam);

            foreach (var chunk in list)
            {
                delParam.Value = chunk.Id;
                await delCmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction as System.Data.Common.DbTransaction;
        command.CommandText = @"
            INSERT INTO ChunkFts(
                ChunkId, DocumentId, IndexNumber, FileName, FilePath, Text, ArticleId, SourceDocumentId, PageNumber
            ) VALUES (
                $chunkId, $docId, $indexNum, $fileName, $filePath, $text, $articleId, $sourceDocId, $pageNumber
            );";

        var chunkIdParam = command.CreateParameter();
        chunkIdParam.ParameterName = "$chunkId";
        command.Parameters.Add(chunkIdParam);

        var docIdParam = command.CreateParameter();
        docIdParam.ParameterName = "$docId";
        command.Parameters.Add(docIdParam);

        var indexNumParam = command.CreateParameter();
        indexNumParam.ParameterName = "$indexNum";
        command.Parameters.Add(indexNumParam);

        var fileNameParam = command.CreateParameter();
        fileNameParam.ParameterName = "$fileName";
        command.Parameters.Add(fileNameParam);

        var filePathParam = command.CreateParameter();
        filePathParam.ParameterName = "$filePath";
        command.Parameters.Add(filePathParam);

        var textParam = command.CreateParameter();
        textParam.ParameterName = "$text";
        command.Parameters.Add(textParam);

        var articleIdParam = command.CreateParameter();
        articleIdParam.ParameterName = "$articleId";
        command.Parameters.Add(articleIdParam);

        var sourceDocIdParam = command.CreateParameter();
        sourceDocIdParam.ParameterName = "$sourceDocId";
        command.Parameters.Add(sourceDocIdParam);

        var pageNumberParam = command.CreateParameter();
        pageNumberParam.ParameterName = "$pageNumber";
        command.Parameters.Add(pageNumberParam);

        foreach (var chunk in list)
        {
            chunkIdParam.Value = chunk.Id;
            docIdParam.Value = chunk.DocumentId;
            indexNumParam.Value = chunk.Index;
            fileNameParam.Value = (object?)chunk.FileName ?? DBNull.Value;
            filePathParam.Value = (object?)chunk.FilePath ?? DBNull.Value;
            textParam.Value = chunk.Text;
            articleIdParam.Value = (object?)chunk.ArticleId ?? DBNull.Value;
            sourceDocIdParam.Value = (object?)chunk.SourceDocumentId ?? DBNull.Value;
            pageNumberParam.Value = chunk.PageNumber.HasValue ? chunk.PageNumber.Value : (object)DBNull.Value;

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        _logger?.LogDebug("[SqliteFtsStore] Successfully indexed {Count} chunks into SQLite FTS5.", list.Count);
    }

    public async Task<IEnumerable<DocumentChunk>> SearchAsync(string query, int limit = 10, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<DocumentChunk>();

        var ftsQuery = SanitizeFtsQuery(query);
        if (string.IsNullOrWhiteSpace(ftsQuery)) return Array.Empty<DocumentChunk>();

        EnsureFtsInitialized();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT ChunkId, DocumentId, IndexNumber, FileName, FilePath, Text, ArticleId, SourceDocumentId, PageNumber, bm25(ChunkFts) as Score
            FROM ChunkFts
            WHERE ChunkFts MATCH $ftsQuery
            ORDER BY Score ASC
            LIMIT $limit;";

        var queryParam = command.CreateParameter();
        queryParam.ParameterName = "$ftsQuery";
        queryParam.Value = ftsQuery;
        command.Parameters.Add(queryParam);

        var limitParam = command.CreateParameter();
        limitParam.ParameterName = "$limit";
        limitParam.Value = Math.Clamp(limit, 1, 50);
        command.Parameters.Add(limitParam);

        var results = new List<DocumentChunk>();

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var chunkId = reader.GetString(0);
                var docId = reader.GetString(1);
                var indexNum = reader.GetInt32(2);
                var fileName = reader.IsDBNull(3) ? null : reader.GetString(3);
                var filePath = reader.IsDBNull(4) ? null : reader.GetString(4);
                var text = reader.GetString(5);
                var articleId = reader.IsDBNull(6) ? null : reader.GetString(6);
                var sourceDocId = reader.IsDBNull(7) ? null : reader.GetString(7);
                var pageNumber = reader.IsDBNull(8) ? (int?)null : Convert.ToInt32(reader.GetValue(8));

                results.Add(new DocumentChunk(
                    Id: chunkId,
                    DocumentId: docId,
                    Text: text,
                    Index: indexNum,
                    FileName: fileName,
                    FilePath: filePath,
                    UploadedAt: DateTime.UtcNow,
                    OriginalFileName: fileName,
                    ArticleId: articleId,
                    SourceDocumentId: sourceDocId,
                    PageNumber: pageNumber
                ));
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SqliteFtsStore] BM25 FTS5 query failed for: {Query}", ftsQuery);
        }

        return results;
    }

    public async Task DeleteChunksByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(documentId)) return;

        EnsureFtsInitialized();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM ChunkFts WHERE DocumentId = $docId;";

        var docIdParam = command.CreateParameter();
        docIdParam.ParameterName = "$docId";
        docIdParam.Value = documentId;
        command.Parameters.Add(docIdParam);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> GetIndexedChunkCountAsync(CancellationToken cancellationToken = default)
    {
        EnsureFtsInitialized();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM ChunkFts;";

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(result);
    }

    public async Task<HashSet<string>> GetIndexedDocumentIdsAsync(CancellationToken cancellationToken = default)
    {
        EnsureFtsInitialized();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT DocumentId FROM ChunkFts;";

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.IsDBNull(0))
            {
                set.Add(reader.GetString(0));
            }
        }
        return set;
    }

    private static readonly HashSet<string> FtsStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        // Danish common stop words
        "er", "for", "og", "i", "paa", "på", "at", "en", "et", "af", "med", "til", "om", "fra", "som", "der",
        "hvad", "hvilken", "hvilke", "kan", "vil", "skal", "den", "det", "de", "ikke", "men", "eller",
        // English common stop words
        "the", "is", "are", "was", "were", "in", "on", "at", "to", "for", "of", "and", "or", "a", "an",
        "what", "which", "how", "with", "by", "from", "it", "this", "that"
    };

    private static string SanitizeFtsQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return string.Empty;
        var tokens = query.Split(new[] { ' ', '\t', '\r', '\n', ',', ';', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
        var meaningfulTerms = new List<string>();
        var stopWordTerms = new List<string>();
        var seenTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddTerm(string val)
        {
            if (!string.IsNullOrWhiteSpace(val) && seenTerms.Add(val))
            {
                var quoted = $"\"{val.Replace("\"", "\"\"")}\"";
                if (FtsStopWords.Contains(val))
                {
                    stopWordTerms.Add(quoted);
                }
                else
                {
                    meaningfulTerms.Add(quoted);
                }
            }
        }

        foreach (var t in tokens)
        {
            var clean = Regex.Replace(t, @"[^\w\.\-\/]", "").Trim();
            if (clean.Length > 0 && !clean.Equals("AND", StringComparison.OrdinalIgnoreCase) && !clean.Equals("OR", StringComparison.OrdinalIgnoreCase) && !clean.Equals("NOT", StringComparison.OrdinalIgnoreCase))
            {
                AddTerm(clean);

                var unhyphenated = clean.Replace("-", "");
                if (unhyphenated.Length == 12 && DocumentRagSystem.Core.Services.EbmProductCodeParser.IsStandard12CharKey(unhyphenated))
                {
                    AddTerm(unhyphenated);
                    AddTerm($"{unhyphenated[..6]}-{unhyphenated.Substring(6, 4)}-{unhyphenated[10..]}");
                }
            }
        }

        // If meaningful domain or technical terms are present, filter out generic stop words to maximize BM25 search speed & ranking precision
        var finalTerms = meaningfulTerms.Count > 0 ? meaningfulTerms : stopWordTerms;
        return finalTerms.Count > 0 ? string.Join(" OR ", finalTerms) : string.Empty;
    }
}
