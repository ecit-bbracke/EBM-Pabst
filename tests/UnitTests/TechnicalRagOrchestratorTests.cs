using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DocumentRagSystem.Core.Interfaces;
using DocumentRagSystem.Core.Models;
using DocumentRagSystem.Core.Services;
using Moq;
using Xunit;

namespace DocumentRagSystem.UnitTests;

public class TechnicalRagOrchestratorTests
{
    [Fact]
    public async Task InputGovernor_ShouldClassifyIntentCorrectly()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.IsAny<string>(), true))
            .ReturnsAsync("""
            {
              "intent": "COMPATIBILITY",
              "confidence": 0.94,
              "entities": [
                { "type": "controller", "name": "ABC-500" },
                { "type": "sensor", "name": "XYZ-20" }
              ],
              "requested_attributes": ["supply_voltage", "signal_type"],
              "constraints": [],
              "clarification_required": false,
              "clarification_reason": null
            }
            """);

        var governor = new InputGovernor(mockLlm.Object);

        // Act
        var result = await governor.GovernInputAsync("Can controller ABC-500 work with sensor XYZ-20?");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("COMPATIBILITY", result.Intent);
        Assert.Equal(0.94, result.Confidence);
        Assert.Equal(2, result.Entities.Count);
        Assert.Equal("ABC-500", result.Entities[0].Name);
    }

    [Fact]
    public void WorkflowRouter_ShouldRouteCorrectly()
    {
        // Arrange
        var router = new WorkflowRouter();
        var govResult = new InputGovernorResult(
            Intent: "TROUBLESHOOTING",
            Confidence: 0.9,
            Entities: new(),
            RequestedAttributes: new(),
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null
        );

        // Act
        var route = router.RouteWorkflow(govResult);

        // Assert
        Assert.Equal(WorkflowType.Diagnostic, route);
    }

    [Fact]
    public async Task EvidenceEvaluator_ShouldClassifyClaimsCorrectly()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.IsAny<string>(), true))
            .ReturnsAsync("""
            [
              {
                "claim": "Maximum voltage is 24V",
                "status": "SUPPORTED",
                "reason": "Explicitly stated in manual.",
                "sources": ["manual.pdf"]
              },
              {
                "claim": "Approved for outdoor use",
                "status": "MISSING",
                "reason": "No outdoor approval found in the provided documentation.",
                "sources": []
              }
            ]
            """);

        var evaluator = new EvidenceEvaluator(mockLlm.Object);
        var chunks = new[] { new DocumentChunk("c1", "doc1", "Voltage range: 12-24V", 0) };

        // Act
        var result = await evaluator.EvaluateEvidenceAsync("What is the voltage?", "The maximum voltage is 24V. It is also approved for outdoor use.", chunks);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Equal("SUPPORTED", result[0].Status);
        Assert.Equal("MISSING", result[1].Status);
    }

    [Fact]
    public async Task TechnicalRagOrchestrator_ShouldExecuteIterativeRetrieval_WhenEvidenceIsMissing()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();

        // 1. Input Governor mock response
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Input Governor")), true))
            .ReturnsAsync("""
            {
              "intent": "SPEC_LOOKUP",
              "confidence": 0.9,
              "entities": [],
              "requested_attributes": [],
              "constraints": [],
              "clarification_required": false,
              "clarification_reason": null
            }
            """);

        // 2. First draft generation
        mockLlm.Setup(x => x.GenerateResponseAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DocumentChunk>>()))
            .ReturnsAsync("First draft response.");

        // 3. First evidence evaluation (claims that a claim is MISSING)
        mockLlm.SetupSequence(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Evidence Layer")), true))
            .ReturnsAsync("""
            [
              {
                "claim": "Required missing info",
                "status": "MISSING",
                "reason": "Missing from first retrieval.",
                "sources": []
              }
            ]
            """) // First evaluation
            .ReturnsAsync("""
            [
              {
                "claim": "Required missing info",
                "status": "SUPPORTED",
                "reason": "Found in second retrieval.",
                "sources": ["manual.pdf"]
              }
            ]
            """); // Second evaluation (now resolved)

        // 4. Targeted query generation
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("missing or conflicting")), false))
            .ReturnsAsync("targeted query");

        // 5. Answer composer & Output Governor approval
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Answer Composer")), false))
            .ReturnsAsync("Final Composed Answer");

        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Output Governor")), true))
            .ReturnsAsync("""
            {
              "approved": true,
              "issues": [],
              "action": "APPROVE"
            }
            """);

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.SetupSequence(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[] { new DocumentChunk("c1", "doc1", "Initial text", 0) })
            .ReturnsAsync(new[] { new DocumentChunk("c2", "doc1", "Targeted retrieved text", 1) });

        var orchestrator = new TechnicalRagOrchestrator(
            new InputGovernor(mockLlm.Object),
            new WorkflowRouter(),
            new EvidenceEvaluator(mockLlm.Object),
            new AnswerComposer(mockLlm.Object),
            new OutputGovernor(mockLlm.Object),
            mockLlm.Object
        );

        // Act
        var (answer, chunks, trace) = await orchestrator.ProcessQueryAsync("How do I fix error 4?", mockVectorStore.Object);

        // Assert
        Assert.Equal("Final Composed Answer", answer);
        Assert.Equal(2, chunks.Count); // Initial chunk + Targeted chunk
        Assert.Equal("SimpleRag", trace.Workflow);
        Assert.True(trace.Retrievals.Count >= 2); // Verify that a second retrieval occurred
    }

    [Fact]
    public async Task OutputGovernor_ShouldRejectUnsupportedClaims()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.IsAny<string>(), true))
            .ReturnsAsync("""
            {
              "approved": false,
              "issues": [
                {
                  "type": "UNSUPPORTED_CLAIM",
                  "claim": "The device is waterproof",
                  "severity": "HIGH"
                }
              ],
              "action": "REGENERATE"
            }
            """);

        var governor = new OutputGovernor(mockLlm.Object);
        var chunks = new[] { new DocumentChunk("c1", "doc1", "IP20 rating (dry indoor use only)", 0) };

        // Act
        var result = await governor.ValidateOutputAsync("Is the unit outdoor proof?", "Yes, the device is waterproof and outdoor proof.", chunks);

        // Assert
        Assert.NotNull(result);
        Assert.False(result.Approved);
        Assert.Equal("REGENERATE", result.Action);
        Assert.Single(result.Issues);
        Assert.Equal("UNSUPPORTED_CLAIM", result.Issues[0].Type);
    }

    [Fact]
    public async Task OutputGovernor_WhenLlmOutputHasLeadingTextOrFormattingIssues_RecoversResultViaLenientParsing()
    {
        // Arrange: LLM returns markdown text with conversational prefix around the JSON
        var mockClient = new Mock<ILlmClient>();
        mockClient.Setup(x => x.GenerateStructuredAsync<OutputGovernorResult>(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LlmStructuredResult<OutputGovernorResult>(
                Value: default,
                Metadata: new LlmExecutionMetadata("MockProvider", "mock-model", 100, 100, 100, false, 1),
                RawContent: "Here is the technical verification:\n```json\n{\n  \"approved\": true,\n  \"issues\": [],\n  \"action\": \"APPROVE\"\n}\n```\nHope this helps!",
                IsSuccess: false,
                ErrorMessage: "Deserialization returned null"
            ));

        var governor = new OutputGovernor(mockClient.Object);
        var chunks = new[] { new DocumentChunk("c1", "doc1", "Voltage: 230 V", 0) };

        // Act
        var result = await governor.ValidateOutputAsync("What is the voltage?", "230 V", chunks);

        // Assert: Must successfully recover the approved validation result rather than failing safe!
        Assert.NotNull(result);
        Assert.True(result.Approved);
        Assert.Equal("APPROVE", result.Action);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task OutputGovernor_UsesAdequateTokenBudgetForComplexValidation()
    {
        // Arrange
        LlmRequest? capturedRequest = null;
        var mockClient = new Mock<ILlmClient>();
        mockClient.Setup(x => x.GenerateStructuredAsync<OutputGovernorResult>(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
            .Callback<LlmRequest, CancellationToken>((req, token) => capturedRequest = req)
            .ReturnsAsync(new LlmStructuredResult<OutputGovernorResult>(
                Value: new OutputGovernorResult(true, new List<OutputGovernorIssue>(), "APPROVE"),
                Metadata: new LlmExecutionMetadata("MockProvider", "mock-model", 100, 100, 100, true, 1),
                RawContent: "{\"approved\": true, \"issues\": [], \"action\": \"APPROVE\"}",
                IsSuccess: true
            ));

        var governor = new OutputGovernor(mockClient.Object);
        var chunks = new[] { new DocumentChunk("c1", "doc1", "Complex comparison specs", 0) };

        // Act
        await governor.ValidateOutputAsync("Compare fan A and fan B", "Detailed comparison table...", chunks);

        // Assert: Must request at least 1024 or 2048 maxOutputTokens to prevent truncated JSON on comparison queries!
        Assert.NotNull(capturedRequest);
        Assert.True(capturedRequest.MaxOutputTokens >= 1024);
    }

    [Fact]
    public async Task OutputGovernor_WhenAnswerContainsAuthorizedGreenTechEcAdvisory_IncludesSystemInstructionDomainRules()
    {
        // Arrange
        LlmRequest? capturedRequest = null;
        var mockClient = new Mock<ILlmClient>();
        mockClient.Setup(x => x.GenerateStructuredAsync<OutputGovernorResult>(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
            .Callback<LlmRequest, CancellationToken>((req, token) => capturedRequest = req)
            .ReturnsAsync(new LlmStructuredResult<OutputGovernorResult>(
                Value: new OutputGovernorResult(true, new List<OutputGovernorIssue>(), "APPROVE"),
                Metadata: new LlmExecutionMetadata("MockProvider", "mock-model", 100, 100, 100, true, 1),
                RawContent: "{\"approved\": true, \"issues\": [], \"action\": \"APPROVE\"}",
                IsSuccess: true
            ));

        var governor = new OutputGovernor(mockClient.Object);
        var chunks = new[] { new DocumentChunk("c1", "doc1", "Maksimal omgivelsestemperatur: +60 °C", 0, FileName: "Art_A4E300AS7201.pdf") };

        var answerWithAdvisory = """
            Maksimal tilladt omgivelsestemperatur for A4E300-AS72-01 er +60 °C.

            ### 💡 Moderne EC-erstatning findes (GreenTech EC)
            Denne model benytter ældre AC-motorteknologi. Det anbefales at overveje den tilsvarende ebm-papst GreenTech EC-serie A3G300 ved nyinstallation eller udskiftning (typisk 30-50% energibesparelse og trinløs 0-10V styring).
            """;

        // Act
        var result = await governor.ValidateOutputAsync("Hvad er maximal temperaturen på A4E300AS7201", answerWithAdvisory, chunks);

        // Assert: Governor approved and instruction explicitly contains GreenTech EC replacement domain rules
        Assert.NotNull(result);
        Assert.True(result.Approved);
        Assert.NotNull(capturedRequest);
        Assert.Contains("GreenTech EC Replacement Recommendations", capturedRequest.SystemInstruction);
    }

    [Fact]
    public async Task TechnicalRagOrchestrator_WhenComparingTwoModels_BalancesRetrievedChunksAcrossBothModels()
    {
        // Arrange: Vector search returns 6 chunks for Model A and 6 chunks for Model B
        var chunksA = Enumerable.Range(0, 6)
            .Select(i => new DocumentChunk($"c_a_{i}", "doc-a", $"Model A (K3G355HA3401) spec chunk {i}", i, FileName: "Data_sheet_K3G355HA3401.pdf", ArticleId: "K3G355HA3401"))
            .ToList();
        var chunksB = Enumerable.Range(0, 6)
            .Select(i => new DocumentChunk($"c_b_{i}", "doc-b", $"Model B (K3G355PI9302) spec chunk {i}", i, FileName: "Data_sheet_K3G355PI9302.pdf", ArticleId: "K3G355PI9302"))
            .ToList();

        var allChunks = chunksA.Concat(chunksB).ToList();

        var mockVector = new Mock<IVectorStore>();
        mockVector.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(allChunks);

        var mockRepo = new Mock<IDocumentRepository>();
        mockRepo.Setup(x => x.GetDocumentsByArticleIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(new List<Document>());

        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Input Governor")), true))
            .ReturnsAsync("""{"intent": "SPEC_LOOKUP", "confidence": 0.98, "entities": [{"type": "fan", "name": "K3G355HA3401"}, {"type": "fan", "name": "K3G355PI9302"}], "requested_attributes": [], "constraints": [], "clarification_required": false, "clarification_reason": null}""");

        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Answer Composer")), false))
            .ReturnsAsync("Comparison table between K3G355HA3401 and K3G355PI9302");

        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Output Governor")), true))
            .ReturnsAsync("""{"approved": true, "issues": [], "action": "APPROVE"}""");

        var orchestrator = new TechnicalRagOrchestrator(
            new InputGovernor(mockLlm.Object),
            new WorkflowRouter(),
            new EvidenceEvaluator(mockLlm.Object),
            new AnswerComposer(mockLlm.Object),
            new OutputGovernor(mockLlm.Object),
            mockLlm.Object,
            documentRepository: mockRepo.Object
        );

        // Act
        var (_, citations, _) = await orchestrator.ProcessQueryAsync("Sammenlign specifikationerne for K3G355HA3401 og K3G355PI9302", mockVector.Object);

        // Assert: Citations must include chunks from BOTH Model A and Model B!
        Assert.NotEmpty(citations);
        Assert.Contains(citations, c => c.FileName != null && c.FileName.Contains("K3G355HA3401"));
        Assert.Contains(citations, c => c.FileName != null && c.FileName.Contains("K3G355PI9302"));
    }

    [Fact]
    public async Task TechnicalRagOrchestrator_whenQueryingUnhyphenatedCode_matchesHyphenatedDocumentTextChunks()
    {
        // GIVEN chunks where the document text contains the official hyphenated model name "K3G355-PI93-02",
        // but the file is named with the unhyphenated code "Data_sheet_US_-_K3G355PI9302_KM260705_.pdf":
        var chunksHyphenated = new List<DocumentChunk>
        {
            new("c_pi_0", "doc-pi", "EC centrifugal module - RadiPac K3G355-PI93-02 400 VAC 3~ 3230 W", 0,
                FileName: "Data_sheet_US_-_K3G355PI9302_KM260705_.pdf", ArticleId: "K3G355PI9302")
        };

        var mockVector = new Mock<IVectorStore>();
        mockVector.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(chunksHyphenated);

        var mockRepo = new Mock<IDocumentRepository>();
        mockRepo.Setup(x => x.GetDocumentsByArticleIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(new List<Document>
            {
                new("doc-pi", "Data_sheet_US_-_K3G355PI9302_KM260705_.pdf", "/uploads/test.pdf", DateTime.UtcNow, DocumentStatus.Processed, ArticleId: "K3G355PI9302", ProductCode: "K3G355PI9302")
            });

        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Input Governor")), true))
            .ReturnsAsync("""{"intent": "SPEC_LOOKUP", "confidence": 0.98, "entities": [{"type": "fan", "name": "K3G355PI9302"}], "requested_attributes": [], "constraints": [], "clarification_required": false, "clarification_reason": null}""");

        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Answer Composer")), false))
            .ReturnsAsync("Specifikationer for K3G355-PI93-02");

        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Output Governor")), true))
            .ReturnsAsync("""{"approved": true, "issues": [], "action": "APPROVE"}""");

        var orchestrator = new TechnicalRagOrchestrator(
            new InputGovernor(mockLlm.Object),
            new WorkflowRouter(),
            new EvidenceEvaluator(mockLlm.Object),
            new AnswerComposer(mockLlm.Object),
            new OutputGovernor(mockLlm.Object),
            mockLlm.Object,
            documentRepository: mockRepo.Object
        );

        // WHEN the user asks for K3G355PI9302 without hyphens:
        var (_, citations, _) = await orchestrator.ProcessQueryAsync("Hvad er specifikationerne for K3G355PI9302?", mockVector.Object);

        // THEN the hyphenated chunk must be matched and included in the citations:
        Assert.NotEmpty(citations);
        Assert.Contains(citations, c => c.FileName != null && c.FileName.Contains("K3G355PI9302"));
    }

    [Fact]
    public async Task technicalRagOrchestrator_whenRefinementProvidesInferredIntent_skipsInputGovernorLlmCall()
    {
        // GIVEN a mocked QueryRefiner that returns InferredIntent = "SPEC_LOOKUP":
        var mockRefiner = new Mock<IConversationalQueryRefiner>();
        mockRefiner
            .Setup(r => r.RefineQueryAsync(It.IsAny<string>(), It.IsAny<ConversationState>()))
            .ReturnsAsync(new QueryRefinementResult(
                OriginalQuestion: "Hvad med støjen?",
                RelationshipToPreviousTurn: "CONTINUES",
                ResolvedQuestion: "Hvad er lydniveauet for K3G560PC0401?",
                EffectiveQuestion: "Hvad er lydniveauet for K3G560PC0401?",
                ActiveEntities: new List<ConversationEntity> { new("fan", "K3G560PC0401") },
                ActiveConstraints: new List<ConversationConstraint>(),
                InferredIntent: "SPEC_LOOKUP"
            ));

        // AND an InputGovernor whose LLM should NEVER be called because of the fast-path:
        var mockGovLlm = new Mock<ILlmService>(MockBehavior.Strict);
        var inputGov = new InputGovernor(mockGovLlm.Object);

        var mockVector = new Mock<IVectorStore>();
        mockVector.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new DocumentChunk("c1", "doc1", "Lydniveau 75 dB", 0, FileName: "doc1.pdf", ArticleId: "K3G560PC0401") });

        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateResponseAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DocumentChunk>>()))
            .ReturnsAsync("Lydniveauet er 75 dB");
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Answer Composer")), false))
            .ReturnsAsync("Lydniveauet er 75 dB");
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Output Governor")), true))
            .ReturnsAsync("""{"approved": true, "issues": [], "action": "APPROVE"}""");

        var orchestrator = new TechnicalRagOrchestrator(
            inputGov,
            new WorkflowRouter(),
            new EvidenceEvaluator(mockLlm.Object),
            new AnswerComposer(mockLlm.Object),
            new OutputGovernor(mockLlm.Object),
            mockLlm.Object,
            queryRefiner: mockRefiner.Object
        );

        // WHEN the query is processed:
        var (answer, _, trace) = await orchestrator.ProcessQueryAsync("Hvad med støjen?", mockVector.Object, "conv-turn2");

        // THEN the inferred intent is adopted directly without calling InputGovernor's LLM:
        Assert.NotNull(trace);
        Assert.Equal("SPEC_LOOKUP", trace.InputGovernor?.Intent);
        mockGovLlm.Verify(x => x.GenerateCompletionAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task TechnicalRagOrchestrator_WhenProcessingReplacementQuery_IncludesDirectDropInCandidateAndSourceModelInCitations()
    {
        // GIVEN a query asking for replacement of K3G280PR04I2 with multiple candidate chunks in vector store:
        var chunksPR = Enumerable.Range(0, 4)
            .Select(i => new DocumentChunk($"c_pr_{i}", "doc-pr", $"Source model K3G280PR04I2 chunk {i}", i, FileName: "Art_K3G280PR04I2-Doc_10124475.pdf", ArticleId: "K3G280PR04I2"))
            .ToList();
        var chunks8300 = Enumerable.Range(0, 4)
            .Select(i => new DocumentChunk($"c_8300_{i}", "doc-8300", $"Direct drop-in replacement 8300100757 VBH0280CSPFS chunk {i}", i, FileName: "Art_8300100757-Doc_10290144.pdf", ArticleId: "8300100757"))
            .ToList();
        var chunks1737 = Enumerable.Range(0, 4)
            .Select(i => new DocumentChunk($"c_1737_{i}", "doc-1737", $"Alternative candidate 8300101737 chunk {i}", i, FileName: "Art_8300101737-Doc_10012242.pdf", ArticleId: "8300101737"))
            .ToList();

        var allChunks = chunks1737.Concat(chunksPR).Concat(chunks8300).ToList();

        var mockVector = new Mock<IVectorStore>();
        mockVector.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(allChunks);
        mockVector.Setup(x => x.GetDocumentsAsync(It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new Document("doc-pr", "Art_K3G280PR04I2-Doc_10124475.pdf", "/uploads/Art_K3G280PR04I2-Doc_10124475.pdf", DateTime.UtcNow,
                    ProductCode: "K3G280PR04I2", Phase: "1~", NominalVoltage: "230 VAC", PowerWatts: 750, DiameterMm: 280),
                new Document("doc-8300", "Art_8300100757-Doc_10290144.pdf", "/uploads/Art_8300100757-Doc_10290144.pdf", DateTime.UtcNow,
                    ProductCode: "8300100757", Phase: "1~", NominalVoltage: "230 VAC", PowerWatts: 800, DiameterMm: 280),
                new Document("doc-1737", "Art_8300101737-Doc_10012242.pdf", "/uploads/Art_8300101737-Doc_10012242.pdf", DateTime.UtcNow,
                    ProductCode: "8300101737", Phase: "1~", NominalVoltage: "230 VAC", PowerWatts: 500, DiameterMm: 280)
            });

        var mockRepo = new Mock<IDocumentRepository>();
        mockRepo.Setup(x => x.GetDocumentsByArticleIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(new List<Document>());

        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Input Governor")), true))
            .ReturnsAsync("""{"intent": "COMPATIBILITY", "confidence": 0.98, "entities": [{"type": "fan", "name": "K3G280PR04I2"}], "requested_attributes": [], "constraints": [], "clarification_required": false, "clarification_reason": null}""");

        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Answer Composer")), false))
            .ReturnsAsync("Erstatning til K3G280PR04I2 er 8300100757");

        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Output Governor")), true))
            .ReturnsAsync("""{"approved": true, "issues": [], "action": "APPROVE"}""");

        var orchestrator = new TechnicalRagOrchestrator(
            new InputGovernor(mockLlm.Object),
            new WorkflowRouter(),
            new EvidenceEvaluator(mockLlm.Object),
            new AnswerComposer(mockLlm.Object),
            new OutputGovernor(mockLlm.Object),
            mockLlm.Object,
            documentRepository: mockRepo.Object
        );

        // WHEN processing replacement query:
        var (_, citations, _) = await orchestrator.ProcessQueryAsync("en erstatning til type K3G280PR04I2", mockVector.Object);

        // THEN citations MUST include chunks for both the primary drop-in replacement 8300100757 AND the source model:
        Assert.NotEmpty(citations);
        Assert.True(citations.Count <= 8, $"Expected at most 8 citations, but got {citations.Count}");
        Assert.Contains(citations, c => c.FileName != null && c.FileName.Contains("8300100757"));
        Assert.Contains(citations, c => c.FileName != null && c.FileName.Contains("K3G280PR04I2"));
    }

    [Fact]
    public async Task TechnicalRagOrchestrator_ShouldExecuteOverviewWorkflow_WhenAskingForAvailableVentilators()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();

        // Input governor intent classification
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Input Governor")), true))
            .ReturnsAsync("""
            {
              "intent": "OVERVIEW",
              "confidence": 0.98,
              "entities": [],
              "requested_attributes": [],
              "constraints": [],
              "clarification_required": false,
              "clarification_reason": null
            }
            """);

        // Overview workflow execution completion
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Overview and Catalog")), false))
            .ReturnsAsync("### Ventilator Oversigt\n- K3G560PC0401 (RadiPac)\n- S4E315BS2035 (Aksial)");

        // Output governor
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Output Governor")), true))
            .ReturnsAsync("""
            {
              "approved": true,
              "issues": [],
              "action": "APPROVE"
            }
            """);

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.GetDocumentsAsync(It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new Document("doc1", "Data_sheet_DA_-_K3G560PC0401_KM260717_ (1).pdf", "/data/k3g.pdf", DateTime.UtcNow),
                new Document("doc2", "Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf", "/data/s4e.pdf", DateTime.UtcNow)
            });

        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c1", "doc1", "K3G560 datasheet excerpt", 0, "Data_sheet_DA_-_K3G560PC0401_KM260717_ (1).pdf")
            });

        var orchestrator = new TechnicalRagOrchestrator(
            new InputGovernor(mockLlm.Object),
            new WorkflowRouter(),
            new EvidenceEvaluator(mockLlm.Object),
            new AnswerComposer(mockLlm.Object),
            new OutputGovernor(mockLlm.Object),
            mockLlm.Object
        );

        // Act
        var (answer, chunks, trace) = await orchestrator.ProcessQueryAsync("What ventilators are there in the system?", mockVectorStore.Object);

        // Assert
        Assert.NotNull(answer);
        Assert.Contains("K3G560PC0401", answer);
        Assert.Equal("Overview", trace.Workflow);
        Assert.NotNull(trace.InputGovernor);
        Assert.Equal("OVERVIEW", trace.InputGovernor.Intent);
    }

    [Fact]
    public async Task TechnicalRagOrchestrator_ShouldBypassLlmEvidenceEvaluation_OnDeterministicDomainWorkflows()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        var parser = new EbmProductCodeParser();

        // 1. Input Governor mock for single product replacement query
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Input Governor")), true))
            .ReturnsAsync("""
            {
              "intent": "COMPATIBILITY",
              "confidence": 0.98,
              "entities": [{"type": "axial_fan", "name": "A3G910-AO83-90"}],
              "requested_attributes": ["replacement", "airflow_direction", "diameter"],
              "constraints": [],
              "clarification_required": false,
              "clarification_reason": null
            }
            """);

        // 2. Answer Composer
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Answer Composer")), false))
            .ReturnsAsync("A3G910-AO83-90 kan erstattes af S3G910 (med gitter) eller W3G910 (i vægring).");

        // 3. Output Governor
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Output Governor")), true))
            .ReturnsAsync("""
            {
              "approved": true,
              "issues": [],
              "action": "APPROVE"
            }
            """);

        var mockEvidenceEvaluator = new Mock<IEvidenceEvaluator>();
        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.GetDocumentsAsync(It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new Document("doc1", "Data_sheet_US_-_A3G910AO8390_KM274579_.pdf", "/data/a3g910.pdf", DateTime.UtcNow)
            });

        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c1", "doc1", "A3G910-AO83-90 datasheet specs", 0)
            });

        var orchestrator = new TechnicalRagOrchestrator(
            new InputGovernor(mockLlm.Object, parser),
            new WorkflowRouter(),
            mockEvidenceEvaluator.Object,
            new AnswerComposer(mockLlm.Object),
            new OutputGovernor(mockLlm.Object),
            mockLlm.Object,
            ebmParser: parser
        );

        // Act
        var (answer, chunks, trace) = await orchestrator.ProcessQueryAsync("Hvilken ventilator kan jeg erstatte en A3G910-AO83-90 med?", mockVectorStore.Object);

        // Assert
        Assert.NotNull(answer);
        Assert.Equal("Compatibility", trace.Workflow);

        // Verify that LLM EvidenceEvaluator was BYPASSED (0 calls made to IEvidenceEvaluator)
        mockEvidenceEvaluator.Verify(x => x.EvaluateEvidenceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<DocumentChunk>>()), Times.Never);

        // Verify that evidence claims were deterministically decoded from EbmProductCodeParser
        Assert.NotEmpty(trace.Evidence);
        Assert.Contains(trace.Evidence, c => c.Claim.Contains("910") && c.Claim.Contains("A3G910"));
        Assert.Contains(trace.Evidence, c => c.Claim.Contains("Impeller Diameter") || c.Claim.Contains("serieerstatning"));
    }

    [Fact]
    public async Task StreamProcessQueryAsync_ShouldFastPathSimpleRag_WithoutIntermediateEvidenceEvaluation()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        var parser = new EbmProductCodeParser();

        // 1. Input Governor mock for SPEC_LOOKUP
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Input Governor")), true))
            .ReturnsAsync("""
            {
              "intent": "SPEC_LOOKUP",
              "confidence": 0.95,
              "entities": [{"type": "fan", "name": "K3G560PC0401"}],
              "requested_attributes": ["voltage", "power"],
              "constraints": [],
              "clarification_required": false,
              "clarification_reason": null
            }
            """);

        var mockEvidenceEvaluator = new Mock<IEvidenceEvaluator>();

        var mockAnswerComposer = new Mock<IAnswerComposer>();
        mockAnswerComposer.Setup(x => x.StreamAnswerAsync(
                It.IsAny<string>(),
                It.IsAny<InputGovernorResult>(),
                It.IsAny<List<EvidenceClaim>>(),
                It.IsAny<List<DocumentChunk>>(),
                It.IsAny<string>(),
                It.IsAny<object?>(),
                It.IsAny<System.Threading.CancellationToken>()))
            .Returns(new[] { "Driftsspænding er 400 VAC.", " Nominel effekt er 3 kW." }.ToAsyncEnumerable());

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c1", "doc1", "K3G560PC0401 spænding 400 VAC, 3 kW", 0, "Data_sheet.pdf")
            });

        var orchestrator = new TechnicalRagOrchestrator(
            new InputGovernor(mockLlm.Object, parser),
            new WorkflowRouter(),
            mockEvidenceEvaluator.Object,
            mockAnswerComposer.Object,
            new OutputGovernor(mockLlm.Object),
            mockLlm.Object,
            ebmParser: parser
        );

        // Act - run stream
        var events = new List<OrchestrationStreamEvent>();
        await foreach (var evt in orchestrator.ProcessQueryStreamAsync("Hvad er spændingen for K3G560PC0401?", mockVectorStore.Object, null))
        {
            events.Add(evt);
        }

        // Assert
        Assert.NotEmpty(events);
        var citationsEvent = events.FirstOrDefault(e => e.EventType == "citations");
        Assert.NotNull(citationsEvent);
        Assert.NotNull(citationsEvent.Chunks);
        Assert.Single(citationsEvent.Chunks);

        var chunkEvents = events.Where(e => e.EventType == "chunk").ToList();
        Assert.Equal(2, chunkEvents.Count);
        Assert.Equal("Driftsspænding er 400 VAC.", chunkEvents[0].Text);

        // Verify that intermediate LLM EvidenceEvaluator was BYPASSED for fast-path SimpleRag
        mockEvidenceEvaluator.Verify(x => x.EvaluateEvidenceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<DocumentChunk>>()), Times.Never);
    }

    [Fact]
    public async Task StreamProcessQueryAsync_WhenOutputGovernorHitsInfrastructureError_PreservesStreamedAnswerWithoutReplacingWithFailure()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        var parser = new EbmProductCodeParser();

        mockLlm.Setup(x => x.GenerateCompletionAsync(It.Is<string>(s => s.Contains("Input Governor")), true))
            .ReturnsAsync("""
            {
              "intent": "SPEC_LOOKUP",
              "confidence": 0.95,
              "entities": [{"type": "fan", "name": "W3G800GG9501"}],
              "requested_attributes": ["voltage"],
              "constraints": [],
              "clarification_required": false,
              "clarification_reason": null
            }
            """);

        var mockEvidenceEvaluator = new Mock<IEvidenceEvaluator>();

        var mockAnswerComposer = new Mock<IAnswerComposer>();
        mockAnswerComposer.Setup(x => x.StreamAnswerAsync(
                It.IsAny<string>(),
                It.IsAny<InputGovernorResult>(),
                It.IsAny<List<EvidenceClaim>>(),
                It.IsAny<List<DocumentChunk>>(),
                It.IsAny<string>(),
                It.IsAny<object?>(),
                It.IsAny<System.Threading.CancellationToken>()))
            .Returns(new[] { "W3G800GG9501 Modbus specifikationer..." }.ToAsyncEnumerable());

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c1", "doc1", "W3G800 Modbus RTU RS-485", 0, "Doc_10129818.pdf")
            });

        // Mock OutputGovernor failing with EMPTY_VALIDATION_RESULT infrastructure error
        var mockOutputGov = new Mock<IOutputGovernor>();
        mockOutputGov.Setup(x => x.ValidateOutputAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<DocumentChunk>>()))
            .ReturnsAsync(new OutputGovernorResult(
                Approved: false,
                Issues: new List<OutputGovernorIssue>
                {
                    new OutputGovernorIssue("EMPTY_VALIDATION_RESULT", "Valideringsudbyderen returnerede et tomt resultat.", "HIGH")
                },
                Action: "FAIL_SAFE"
            ));

        var orchestrator = new TechnicalRagOrchestrator(
            new InputGovernor(mockLlm.Object, parser),
            new WorkflowRouter(),
            mockEvidenceEvaluator.Object,
            mockAnswerComposer.Object,
            mockOutputGov.Object,
            mockLlm.Object,
            ebmParser: parser
        );

        // Act - run stream
        var events = new List<OrchestrationStreamEvent>();
        await foreach (var evt in orchestrator.ProcessQueryStreamAsync("hvilken modbus version er der på W3G800GG9501", mockVectorStore.Object, null))
        {
            events.Add(evt);
        }

        // Assert - must NOT emit a 'replace' event when failure is purely infrastructure
        Assert.DoesNotContain(events, e => e.EventType == "replace");
        var chunkEvents = events.Where(e => e.EventType == "chunk").ToList();
        Assert.Single(chunkEvents);
        Assert.Contains("W3G800GG9501 Modbus specifikationer...", chunkEvents[0].Text);
    }

    [Fact]
    public async Task StreamProcessQueryAsync_WithTargetProduct_ShouldFilterCitationsToTargetProductChunks()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        var parser = new EbmProductCodeParser();

        var mockEvidenceEvaluator = new Mock<IEvidenceEvaluator>();
        var mockAnswerComposer = new Mock<IAnswerComposer>();
        mockAnswerComposer.Setup(x => x.StreamAnswerAsync(
                It.IsAny<string>(),
                It.IsAny<InputGovernorResult>(),
                It.IsAny<List<EvidenceClaim>>(),
                It.IsAny<List<DocumentChunk>>(),
                It.IsAny<string>(),
                It.IsAny<object?>(),
                It.IsAny<System.Threading.CancellationToken>()))
            .Returns(new[] { "Ja, K3G560PC0401 er kompatibel med 400V." }.ToAsyncEnumerable());

        var mockVectorStore = new Mock<IVectorStore>();
        // Return 1 target product chunk and 3 unrelated fan chunks (e.g. from 8300 and A3G910)
        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c_target", "doc_target", "K3G560PC0401 400V 50/60Hz 3~", 0, "Data_sheet_DA_-_K3G560PC0401_KM260717_.pdf"),
                new DocumentChunk("c_unrelated_1", "doc_8300", "8300100799 centrifugal fan 400V", 0, "Data_sheet_US_-_8300100799.pdf"),
                new DocumentChunk("c_unrelated_2", "doc_a3g", "A3G910 axial fan 400V", 0, "Data_sheet_US_-_A3G910AO8390.pdf")
            });

        var orchestrator = new TechnicalRagOrchestrator(
            new InputGovernor(mockLlm.Object, parser),
            new WorkflowRouter(),
            mockEvidenceEvaluator.Object,
            mockAnswerComposer.Object,
            new OutputGovernor(mockLlm.Object),
            mockLlm.Object,
            ebmParser: parser
        );

        // Act - query specifically about K3G560PC0401
        var events = new List<OrchestrationStreamEvent>();
        await foreach (var evt in orchestrator.ProcessQueryStreamAsync("Er K3G560PC0401 kompatibel med 400V?", mockVectorStore.Object, null))
        {
            events.Add(evt);
        }

        // Assert
        var citationsEvent = events.FirstOrDefault(e => e.EventType == "citations");
        Assert.NotNull(citationsEvent);
        Assert.NotNull(citationsEvent.Chunks);

        // Citations MUST only contain the target product chunk and exclude unrelated products
        Assert.Single(citationsEvent.Chunks);
        Assert.Equal("c_target", citationsEvent.Chunks[0].Id);
        Assert.Contains("K3G560PC0401", citationsEvent.Chunks[0].FileName);
        Assert.DoesNotContain(citationsEvent.Chunks, c => c.Id == "c_unrelated_1" || c.Id == "c_unrelated_2");
    }
}
