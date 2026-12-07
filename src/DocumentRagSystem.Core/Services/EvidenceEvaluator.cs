using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DocumentRagSystem.Core.Interfaces;
using DocumentRagSystem.Core.Models;
using Microsoft.Extensions.Logging;

namespace DocumentRagSystem.Core.Services;

public interface IEvidenceEvaluator
{
    Task<List<EvidenceClaim>> EvaluateEvidenceAsync(
        string question,
        string draftResponse,
        IEnumerable<DocumentChunk> chunks
    );
}

public sealed record EvidenceClaimsEnvelope(
    [property: System.Text.Json.Serialization.JsonPropertyName("claims")] List<EvidenceClaim>? Claims
);

public class EvidenceEvaluator : IEvidenceEvaluator
{
    private readonly ILlmClient _llmClient;
    private readonly ILogger<EvidenceEvaluator>? _logger;

    public EvidenceEvaluator(ILlmClient llmClient, ILogger<EvidenceEvaluator>? logger = null)
    {
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _logger = logger;
    }

    public EvidenceEvaluator(ILlmClientResolver resolver, ILogger<EvidenceEvaluator>? logger = null)
        : this(resolver?.Resolve(LlmPurpose.EvidenceEvaluator) ?? throw new ArgumentNullException(nameof(resolver)), logger)
    {
    }

    public EvidenceEvaluator(ILlmService llmService, ILogger<EvidenceEvaluator>? logger = null)
        : this(new LlmServiceToClientAdapter(llmService), logger)
    {
    }

    private const string SystemInstruction = """
You are the Evidence Layer evaluator for an industrial ventilation & motor system (ebm-papst domain).
Identify technical claims in the draft response and evaluate each against retrieved documentation:
- SUPPORTED: directly stated in documentation
- DERIVED: follows logically or via ebm-papst domain rules (e.g. 12th digit 1=airflow V, 2=airflow A)
- CONFLICTING: sources disagree
- MISSING: not mentioned

Output JSON object:
{
  "claims": [
    {
      "claim": "exact claim",
      "status": "SUPPORTED | DERIVED | CONFLICTING | MISSING",
      "reason": "explanation",
      "sources": ["doc name"]
    }
  ]
}
""";

    public async Task<List<EvidenceClaim>> EvaluateEvidenceAsync(
        string question,
        string draftResponse,
        IEnumerable<DocumentChunk> chunks
    )
    {
        if (string.IsNullOrWhiteSpace(question))
            throw new ArgumentNullException(nameof(question));

        var chunkList = chunks.ToList();
        var contextText = string.Join("\n\n", chunkList.Select(c => $"[Source: {c.FileName ?? c.DocumentId}] {c.Text}"));
        var userPrompt = $"Question: {question}\nDraft Response: {draftResponse}\n\nContext:\n{contextText}";

        var stopwatch = Stopwatch.StartNew();
        _logger?.LogInformation(
            "[EvidenceEvaluator] Executing evidence evaluation prompt ({PromptLength} chars) against {ChunkCount} context chunks.\nPrompt:\n{Prompt}",
            userPrompt.Length, chunkList.Count, userPrompt);

        try
        {
            var req = LlmRequest.FromPrompt(
                userPrompt,
                requireJson: true,
                systemInstruction: SystemInstruction,
                temperature: 0.0,
                maxOutputTokens: 1536);

            var structuredRes = await _llmClient.GenerateStructuredAsync<EvidenceClaimsEnvelope>(req);
            stopwatch.Stop();

            List<EvidenceClaim>? result = null;
            if (structuredRes.Value?.Claims != null && structuredRes.Value.Claims.Count > 0)
            {
                result = structuredRes.Value.Claims;
            }
            else if (!string.IsNullOrWhiteSpace(structuredRes.RawContent))
            {
                // Lenient recovery: try standard deserialize or recover completed claims from truncated JSON
                result = TryRecoverClaimsFromRawContent(structuredRes.RawContent);
            }

            if (result != null && result.Count > 0)
            {
                int supported = result.Count(c => c.Status == "SUPPORTED");
                int derived = result.Count(c => c.Status == "DERIVED");
                int conflicting = result.Count(c => c.Status == "CONFLICTING");
                int missing = result.Count(c => c.Status == "MISSING");

                _logger?.LogInformation(
                    "[EvidenceEvaluator] Completed in {DurationMs}ms. Evaluated {TotalClaims} claims (Supported: {Supported}, Derived: {Derived}, Conflicting: {Conflicting}, Missing: {Missing}).",
                    stopwatch.ElapsedMilliseconds, result.Count, supported, derived, conflicting, missing);

                return result;
            }
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger?.LogWarning(ex, "[EvidenceEvaluator] Error after {DurationMs}ms: {Message}.", stopwatch.ElapsedMilliseconds, ex.Message);
        }

        return new List<EvidenceClaim>();
    }

    private static List<EvidenceClaim>? TryRecoverClaimsFromRawContent(string rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
            return null;

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        // 1. Try standard deserialization as List<EvidenceClaim> or EvidenceClaimsEnvelope
        try
        {
            var listResult = JsonSerializer.Deserialize<List<EvidenceClaim>>(rawContent, options);
            if (listResult != null && listResult.Count > 0)
                return listResult;
        }
        catch
        {
            // Ignore and proceed to defensive recovery
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<EvidenceClaimsEnvelope>(rawContent, options);
            if (envelope?.Claims != null && envelope.Claims.Count > 0)
                return envelope.Claims;
        }
        catch
        {
            // Ignore and proceed to defensive recovery
        }

        // 2. Defensive recovery of individual completed claim objects
        // If the LLM ran out of tokens while generating claim #N, earlier claims are fully valid JSON objects.
        try
        {
            var claims = new List<EvidenceClaim>();
            var objectMatches = System.Text.RegularExpressions.Regex.Matches(
                rawContent,
                @"\{[^{}]*""claim""[^{}]*""status""[^{}]*\}|\{[^{}]*""status""[^{}]*""claim""[^{}]*\}",
                System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            foreach (System.Text.RegularExpressions.Match m in objectMatches)
            {
                try
                {
                    var parsedClaim = JsonSerializer.Deserialize<EvidenceClaim>(m.Value, options);
                    if (parsedClaim != null && !string.IsNullOrWhiteSpace(parsedClaim.Claim) && !string.IsNullOrWhiteSpace(parsedClaim.Status))
                    {
                        claims.Add(parsedClaim);
                    }
                }
                catch
                {
                    // Ignore unparseable fragment
                }
            }

            if (claims.Count > 0)
                return claims;

            // 3. Bracket-closing repair: find last complete object and close enclosing array and object
            var lastBrace = rawContent.LastIndexOf('}');
            if (lastBrace > 0)
            {
                var candidate = rawContent.Substring(0, lastBrace + 1);
                var isArray = candidate.TrimStart().StartsWith('[');

                if (!candidate.Contains(']'))
                    candidate += "]";

                if (isArray)
                {
                    var listResult = JsonSerializer.Deserialize<List<EvidenceClaim>>(candidate, options);
                    if (listResult != null && listResult.Count > 0)
                        return listResult;
                }
                else
                {
                    if (!candidate.TrimEnd().EndsWith("}"))
                        candidate += "}";

                    var repairedEnvelope = JsonSerializer.Deserialize<EvidenceClaimsEnvelope>(candidate, options);
                    if (repairedEnvelope?.Claims != null && repairedEnvelope.Claims.Count > 0)
                    {
                        return repairedEnvelope.Claims;
                    }
                }
            }
        }
        catch
        {
            // Lenient recovery failed, fall through to null
        }

        return null;
    }
}
