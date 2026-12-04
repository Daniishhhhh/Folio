using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.Data.Sqlite;

namespace Folio.Persistence;

public sealed record CategoryAggregateSummary(
    MediaKind DetectedMediaKind,
    MediaCategory Category,
    int ItemCount,
    double AverageConfidence);

public interface IClassificationResultRepository
{
    Task UpsertAsync(ClassificationResult result, CancellationToken cancellationToken);
    Task<ClassificationResult?> GetByScannedFileIdAsync(Guid scannedFileId, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<Guid, ClassificationResult>> GetAllByFileIdAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<CategoryAggregateSummary>> GetCategoryAggregatesAsync(CancellationToken cancellationToken);
}

public sealed class ClassificationResultRepository : IClassificationResultRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public ClassificationResultRepository(ISqliteConnectionFactory connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
    }

    public async Task UpsertAsync(ClassificationResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);

        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ClassificationResult (
                Id, ScannedFileId, ModelId, ModelVersion, ModelSha256, PredictedCategory,
                ConfidenceScore, IsLowConfidence, ConfidenceThreshold, ExplanationSummary,
                TopCandidatesJson, SignalBreakdownJson, UserOverrideCategory, ClassifiedAtUtc)
            VALUES (
                $id, $scannedFileId, $modelId, $modelVersion, $modelSha256, $predictedCategory,
                $confidenceScore, $isLowConfidence, $confidenceThreshold, $explanationSummary,
                $topCandidatesJson, $signalBreakdownJson, $userOverrideCategory, $classifiedAtUtc)
            ON CONFLICT(ScannedFileId) DO UPDATE SET
                ModelId = excluded.ModelId,
                ModelVersion = excluded.ModelVersion,
                ModelSha256 = excluded.ModelSha256,
                PredictedCategory = excluded.PredictedCategory,
                ConfidenceScore = excluded.ConfidenceScore,
                IsLowConfidence = excluded.IsLowConfidence,
                ConfidenceThreshold = excluded.ConfidenceThreshold,
                ExplanationSummary = excluded.ExplanationSummary,
                TopCandidatesJson = excluded.TopCandidatesJson,
                SignalBreakdownJson = excluded.SignalBreakdownJson,
                ClassifiedAtUtc = excluded.ClassifiedAtUtc;
            """;

        cmd.Parameters.AddWithValue("$id", result.Id.ToString("N"));
        cmd.Parameters.AddWithValue("$scannedFileId", result.ScannedFileId.ToString("N"));
        cmd.Parameters.AddWithValue("$modelId", result.ModelId);
        cmd.Parameters.AddWithValue("$modelVersion", result.ModelVersion);
        cmd.Parameters.AddWithValue("$modelSha256", result.ModelSha256);
        cmd.Parameters.AddWithValue("$predictedCategory", result.PredictedCategory.ToString());
        cmd.Parameters.AddWithValue("$confidenceScore", result.ConfidenceScore);
        cmd.Parameters.AddWithValue("$isLowConfidence", result.IsLowConfidence ? 1 : 0);
        cmd.Parameters.AddWithValue("$confidenceThreshold", result.ConfidenceThreshold);
        cmd.Parameters.AddWithValue("$explanationSummary", result.ExplanationSummary);
        cmd.Parameters.AddWithValue("$topCandidatesJson", result.TopCandidatesJson);
        cmd.Parameters.AddWithValue("$signalBreakdownJson", result.SignalBreakdownJson);
        cmd.Parameters.AddWithValue(
            "$userOverrideCategory",
            result.UserOverrideCategory.HasValue ? result.UserOverrideCategory.Value.ToString() : DBNull.Value);
        cmd.Parameters.AddWithValue("$classifiedAtUtc", result.ClassifiedAtUtc.ToString("O", CultureInfo.InvariantCulture));

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ClassificationResult?> GetByScannedFileIdAsync(Guid scannedFileId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                Id, ScannedFileId, ModelId, ModelVersion, ModelSha256, PredictedCategory,
                ConfidenceScore, IsLowConfidence, ConfidenceThreshold, ExplanationSummary,
                TopCandidatesJson, SignalBreakdownJson, UserOverrideCategory, ClassifiedAtUtc
            FROM ClassificationResult
            WHERE ScannedFileId = $scannedFileId;
            """;
        cmd.Parameters.AddWithValue("$scannedFileId", scannedFileId.ToString("N"));

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadClassificationResult(reader);
    }

    public async Task<IReadOnlyDictionary<Guid, ClassificationResult>> GetAllByFileIdAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                Id, ScannedFileId, ModelId, ModelVersion, ModelSha256, PredictedCategory,
                ConfidenceScore, IsLowConfidence, ConfidenceThreshold, ExplanationSummary,
                TopCandidatesJson, SignalBreakdownJson, UserOverrideCategory, ClassifiedAtUtc
            FROM ClassificationResult;
            """;

        Dictionary<Guid, ClassificationResult> results = [];
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ClassificationResult item = ReadClassificationResult(reader);
            results[item.ScannedFileId] = item;
        }

        return results;
    }

    private static ClassificationResult ReadClassificationResult(SqliteDataReader reader) =>
        new(
            Guid.ParseExact(reader.GetString(0), "N"),
            Guid.ParseExact(reader.GetString(1), "N"),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            Enum.Parse<MediaCategory>(reader.GetString(5)),
            reader.GetDouble(6),
            reader.GetInt64(7) == 1,
            reader.GetDouble(8),
            reader.GetString(9),
            reader.GetString(10),
            reader.GetString(11),
            reader.IsDBNull(12) ? null : Enum.Parse<MediaCategory>(reader.GetString(12)),
            DateTimeOffset.Parse(reader.GetString(13), CultureInfo.InvariantCulture));

    public async Task<IReadOnlyList<CategoryAggregateSummary>> GetCategoryAggregatesAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                sf.DetectedMediaKind,
                COALESCE(cr.UserOverrideCategory, cr.PredictedCategory) AS EffectiveCategory,
                COUNT(*),
                COALESCE(AVG(cr.ConfidenceScore), 0.0)
            FROM ClassificationResult cr
            INNER JOIN ScannedFile sf ON sf.Id = cr.ScannedFileId
            WHERE sf.ScanStatus IN ('Discovered', 'Inspected')
            GROUP BY sf.DetectedMediaKind, EffectiveCategory;
            """;

        List<CategoryAggregateSummary> results = [];
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            MediaKind mediaKind = Enum.Parse<MediaKind>(reader.GetString(0));
            MediaCategory category = Enum.Parse<MediaCategory>(reader.GetString(1));
            int count = checked((int)reader.GetInt64(2));
            double avgConfidence = reader.GetDouble(3);
            results.Add(new CategoryAggregateSummary(mediaKind, category, count, avgConfidence));
        }

        return results;
    }
}
