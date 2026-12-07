using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DocumentRagSystem.Core.Interfaces;
using DocumentRagSystem.Core.Models;
using DocumentRagSystem.Core.Services;
using FluentAssertions;
using Moq;
using Xunit;

namespace DocumentRagSystem.UnitTests;

public class EvidenceEvaluatorLenientRecoveryTests
{
    [Fact]
    public async Task evaluateEvidenceAsync_whenJsonTruncatedMidStream_shouldRecoverCompletedClaims()
    {
        // GIVEN a truncated raw JSON response from an LLM that ran out of tokens while generating the second claim:
        const string truncatedJson = """
        {
          "claims": [
            {
              "claim": "K3G560-PC04-01 er nominel spænding 400 VAC (3~)",
              "status": "SUPPORTED",
              "reason": "Dokumenteret i datablad side 1",
              "sources": ["Art_K3G560PC0401-Doc_10128595.pdf"]
            },
            {
              "claim": "Spændingsområdet er 380-480 VAC",
              "status": "SUPPORTED",
              "reason": "Dokumenteret i datablad side 1 under nominelle data",
              "sources": ["Art_K3G560PC0401-Doc_9422380.pdf"]
            },
            {
              "claim": "Effektforbrug er 5000 W (5,0 kW
        """;

        var mockLlmClient = new Mock<ILlmClient>();
        var metadata = new LlmExecutionMetadata("Gemini", "gemini-3.6-flash", 500, 100, 100, false, 1);
        var failMeta = metadata with { StructuredOutputValid = false, Error = "Unexpected end of JSON" };

        mockLlmClient
            .Setup(c => c.GenerateStructuredAsync<EvidenceClaimsEnvelope>(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LlmStructuredResult<EvidenceClaimsEnvelope>(null, failMeta, truncatedJson, IsSuccess: false, ErrorMessage: "Unexpected end of JSON"));

        var evaluator = new EvidenceEvaluator(mockLlmClient.Object);
        var chunks = new List<DocumentChunk>
        {
            new("1", "doc1", "K3G560-PC04-01 400V 5000W", 0, "Art_K3G560PC0401-Doc_10128595.pdf")
        };

        // WHEN we evaluate evidence:
        var result = await evaluator.EvaluateEvidenceAsync("Er den 400V?", "Den er 400V.", chunks);

        // THEN it should defensively recover the two complete claims before truncation:
        result.Should().NotBeNull();
        result.Should().HaveCount(2);
        result[0].Claim.Should().Be("K3G560-PC04-01 er nominel spænding 400 VAC (3~)");
        result[0].Status.Should().Be("SUPPORTED");
        result[1].Claim.Should().Be("Spændingsområdet er 380-480 VAC");
        result[1].Status.Should().Be("SUPPORTED");
    }

    [Fact]
    public async Task evaluateEvidenceAsync_whenBracketsNeedClosing_shouldRepairAndReturnClaims()
    {
        // GIVEN a truncated response missing only array and object closures:
        const string missingClosingBrackets = """
        {
          "claims": [
            {
              "claim": "Blæseren yder 11760 m3/h",
              "status": "SUPPORTED",
              "reason": "Testdata",
              "sources": ["doc.pdf"]
            }
        """;

        var mockLlmClient = new Mock<ILlmClient>();
        var metadata = new LlmExecutionMetadata("Gemini", "gemini-3.6-flash", 500, 100, 100, false, 1);
        var failMeta = metadata with { StructuredOutputValid = false, Error = "Unclosed brackets" };

        mockLlmClient
            .Setup(c => c.GenerateStructuredAsync<EvidenceClaimsEnvelope>(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LlmStructuredResult<EvidenceClaimsEnvelope>(null, failMeta, missingClosingBrackets, IsSuccess: false, ErrorMessage: "Unclosed brackets"));

        var evaluator = new EvidenceEvaluator(mockLlmClient.Object);
        var chunks = new List<DocumentChunk>
        {
            new("1", "doc1", "Ydelse 11760", 0, "doc.pdf")
        };

        // WHEN evaluated:
        var result = await evaluator.EvaluateEvidenceAsync("Ydelse?", "11760", chunks);

        // THEN the claim must be recovered:
        result.Should().NotBeNull();
        result.Should().HaveCount(1);
        result[0].Claim.Should().Be("Blæseren yder 11760 m3/h");
        result[0].Status.Should().Be("SUPPORTED");
    }

    [Fact]
    public async Task evaluateEvidenceAsync_whenPropertiesInReversedOrderAndTruncated_shouldRecoverClaims()
    {
        // GIVEN a truncated JSON response where "status" appears before "claim":
        const string reversedOrderJson = """
        {
          "claims": [
            {
              "status": "SUPPORTED",
              "claim": "Spænding er 230 VAC",
              "sources": ["datasheet.pdf"]
            },
            {
              "status": "DERIVED",
              "claim": "Ufuldstændig på grund af afbrydelse
        """;

        var mockLlmClient = new Mock<ILlmClient>();
        var metadata = new LlmExecutionMetadata("Gemini", "gemini-3.6-flash", 500, 100, 100, false, 1);
        var failMeta = metadata with { StructuredOutputValid = false, Error = "Truncated" };

        mockLlmClient
            .Setup(c => c.GenerateStructuredAsync<EvidenceClaimsEnvelope>(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LlmStructuredResult<EvidenceClaimsEnvelope>(null, failMeta, reversedOrderJson, IsSuccess: false, ErrorMessage: "Truncated"));

        var evaluator = new EvidenceEvaluator(mockLlmClient.Object);
        var chunks = new List<DocumentChunk>
        {
            new("1", "doc1", "230 VAC", 0, "datasheet.pdf")
        };

        // WHEN we evaluate evidence:
        var result = await evaluator.EvaluateEvidenceAsync("Spænding?", "230V", chunks);

        // THEN the completed claim with reversed property order must be recovered:
        result.Should().NotBeNull();
        result.Should().HaveCount(1);
        result[0].Claim.Should().Be("Spænding er 230 VAC");
        result[0].Status.Should().Be("SUPPORTED");
    }

    [Fact]
    public async Task evaluateEvidenceAsync_whenRawArrayReturnedAndTruncated_shouldRecoverClaims()
    {
        // GIVEN a truncated response formatted as a raw array instead of an envelope object:
        const string rawArrayTruncatedJson = """
        [
          {
            "claim": "Luftmængde er 1000 m3/h",
            "status": "SUPPORTED",
            "reason": "Målt ved 100 Pa",
            "sources": ["curve.pdf"]
          },
          {
            "claim": "Strøm er 2.5A
        """;

        var mockLlmClient = new Mock<ILlmClient>();
        var metadata = new LlmExecutionMetadata("Gemini", "gemini-3.6-flash", 500, 100, 100, false, 1);
        var failMeta = metadata with { StructuredOutputValid = false, Error = "Truncated array" };

        mockLlmClient
            .Setup(c => c.GenerateStructuredAsync<EvidenceClaimsEnvelope>(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LlmStructuredResult<EvidenceClaimsEnvelope>(null, failMeta, rawArrayTruncatedJson, IsSuccess: false, ErrorMessage: "Truncated array"));

        var evaluator = new EvidenceEvaluator(mockLlmClient.Object);
        var chunks = new List<DocumentChunk>
        {
            new("1", "doc1", "1000 m3/h", 0, "curve.pdf")
        };

        // WHEN evaluated:
        var result = await evaluator.EvaluateEvidenceAsync("Luftmængde?", "1000", chunks);

        // THEN the first claim must be recovered from the array:
        result.Should().NotBeNull();
        result.Should().HaveCount(1);
        result[0].Claim.Should().Be("Luftmængde er 1000 m3/h");
        result[0].Status.Should().Be("SUPPORTED");
    }
}
