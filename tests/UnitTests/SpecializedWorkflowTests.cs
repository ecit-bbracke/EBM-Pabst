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

public class SpecializedWorkflowTests
{
    [Fact]
    public async Task ComparisonWorkflow_ShouldPerformIndependentRetrievalsAndFormatStructurally()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.IsAny<string>(), true))
            .ReturnsAsync("""
            {
              "entities": {
                "Model A": {
                  "name": "Model A",
                  "attributes": {
                    "supply_voltage": {
                      "value": "18-30 VDC",
                      "source": "Model A manual"
                    },
                    "communication_protocol": {
                      "value": "Modbus RTU",
                      "source": "Model A datasheet"
                    }
                  }
                },
                "Model B": {
                  "name": "Model B",
                  "attributes": {
                    "supply_voltage": {
                      "value": "24 VDC",
                      "source": "Model B specifications"
                    },
                    "communication_protocol": {
                      "value": "CANopen",
                      "source": "Model B manual"
                    }
                  }
                }
              }
            }
            """);

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.SearchAsync("Model A specifications supply_voltage communication_protocol", It.IsAny<int>()))
            .ReturnsAsync(new[] { new DocumentChunk("c1", "docA", "Model A operates on 18-30 VDC and supports Modbus RTU.", 0) });

        mockVectorStore.Setup(x => x.SearchAsync("Model B specifications supply_voltage communication_protocol", It.IsAny<int>()))
            .ReturnsAsync(new[] { new DocumentChunk("c2", "docB", "Model B has 24 VDC nominal supply and CANopen interface.", 0) });

        var executor = new ComparisonWorkflowExecutor(mockLlm.Object);
        var governorResult = new InputGovernorResult(
            Intent: "COMPARISON",
            Confidence: 0.99,
            Entities: new List<EntityInfo>
            {
                new EntityInfo("controller", "Model A"),
                new EntityInfo("controller", "Model B")
            },
            RequestedAttributes: new List<string> { "supply_voltage", "communication_protocol" },
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null
        );

        // Act
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "Compare Model A and Model B supply voltage and communication protocol",
            governorResult,
            mockVectorStore.Object
        );

        // Assert
        Assert.NotNull(draftResponse);
        Assert.Contains("**Model A**", draftResponse);
        Assert.Contains("supply_voltage: 18-30 VDC", draftResponse);
        Assert.Contains("**Model B**", draftResponse);
        Assert.Contains("communication_protocol: CANopen", draftResponse);

        Assert.Equal(2, contextChunks.Count);
        Assert.Contains(contextChunks, c => c.Id == "c1");
        Assert.Contains(contextChunks, c => c.Id == "c2");

        var comparisonResult = workflowData as ComparisonResult;
        Assert.NotNull(comparisonResult);
        Assert.True(comparisonResult.Entities.ContainsKey("Model A"));
        Assert.True(comparisonResult.Entities.ContainsKey("Model B"));
        Assert.Equal("18-30 VDC", comparisonResult.Entities["Model A"].Attributes["supply_voltage"].Value);
    }

    [Fact]
    public async Task comparisonWorkflow_whenIsStreamingTrue_shouldBypassIntermediateLlmAndReturnFastDraft()
    {
        // GIVEN a ComparisonWorkflowExecutor with a mocked ILlmService that should NEVER be called in streaming:
        var mockLlm = new Mock<ILlmService>(MockBehavior.Strict);
        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new DocumentChunk("c1", "doc1", "Chunk text", 0) });

        var executor = new ComparisonWorkflowExecutor(mockLlm.Object);
        var governorResult = new InputGovernorResult(
            Intent: "COMPARISON",
            Confidence: 0.99,
            Entities: new List<EntityInfo>
            {
                new("fan", "A6E450AP0201"),
                new("fan", "A6E450AP0202")
            },
            RequestedAttributes: new List<string> { "airflow_direction" },
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null
        );

        // WHEN executed with isStreaming = true:
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "Sammenlign A6E450AP0201 og A6E450AP0202",
            governorResult,
            mockVectorStore.Object,
            isStreaming: true
        );

        // THEN it must return immediately with deterministic ebm domain evaluation and without calling the intermediate LLM:
        Assert.NotNull(draftResponse);
        Assert.Contains("Typenøgle-afkodning", draftResponse);
        Assert.Contains("A6E450AP0201", draftResponse);
        Assert.Contains("A6E450AP0202", draftResponse);

        var compResult = workflowData as ComparisonResult;
        Assert.NotNull(compResult);
        Assert.NotNull(compResult.EbmEvaluation);

        // Verify the intermediate LLM was NEVER called (saving 3-4 seconds of latency!):
        mockLlm.Verify(x => x.GenerateCompletionAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task CompatibilityWorkflow_ShouldCheckSpecificDimensionsAndComputeOverallStatus()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.IsAny<string>(), true))
            .ReturnsAsync("""
            {
              "checks": [
                {
                  "dimension": "supply_voltage",
                  "source_value": "24 VDC +/-10%",
                  "target_requirement": "18-30 VDC",
                  "status": "COMPATIBLE",
                  "reason": "The voltage ranges match."
                },
                {
                  "dimension": "communication_protocol",
                  "source_value": "Modbus RTU",
                  "target_requirement": "CANopen",
                  "status": "INCOMPATIBLE",
                  "reason": "Protocols are fundamentally incompatible without an adapter."
                }
              ],
              "status": "INCOMPATIBLE",
              "reason": "The communication protocols do not match."
            }
            """);

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[] { new DocumentChunk("c1", "doc1", "Wiring and protocols compatibility context.", 0) });

        var executor = new CompatibilityWorkflowExecutor(mockLlm.Object);
        var governorResult = new InputGovernorResult(
            Intent: "COMPATIBILITY",
            Confidence: 0.95,
            Entities: new List<EntityInfo>
            {
                new EntityInfo("controller", "ABC-500"),
                new EntityInfo("sensor", "XYZ-20")
            },
            RequestedAttributes: new List<string> { "supply_voltage", "communication_protocol" },
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null
        );

        // Act
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "Can controller ABC-500 work with sensor XYZ-20?",
            governorResult,
            mockVectorStore.Object
        );

        // Assert
        Assert.NotNull(draftResponse);
        Assert.Contains("**Overall Status: INCOMPATIBLE**", draftResponse);
        Assert.Contains("The communication protocols do not match.", draftResponse);
        Assert.Contains("supply_voltage", draftResponse, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("communication_protocol", draftResponse, StringComparison.OrdinalIgnoreCase);

        var compatResult = workflowData as CompatibilityResult;
        Assert.NotNull(compatResult);
        Assert.Equal("INCOMPATIBLE", compatResult.Status);
        Assert.Equal(2, compatResult.Checks.Count);
        Assert.Equal("COMPATIBLE", compatResult.Checks[0].Status);
        Assert.Equal("INCOMPATIBLE", compatResult.Checks[1].Status);
    }

    [Fact]
    public async Task DiagnosticWorkflow_ShouldExtractTroubleshootingStepsAndCandidateCauses()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.IsAny<string>(), true))
            .ReturnsAsync("""
            {
              "causes": [
                {
                  "cause": "Input voltage drops below 18V under load",
                  "status": "SUPPORTED",
                  "evidence": ["Section 4.1.2 Power Supply Troubleshooting"],
                  "check": "Measure voltage across terminals 1 and 2 with fan running at max speed.",
                  "expected_result": "24 VDC +/- 10%"
                }
              ],
              "troubleshooting_steps": [
                "Verify mains power is present.",
                "Measure terminal voltage under active load.",
                "Inspect wiring for signs of high resistance or degradation."
              ]
            }
            """);

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[] { new DocumentChunk("c1", "doc1", "Troubleshooting guide for error 4 power drop issues.", 0) });

        var executor = new DiagnosticWorkflowExecutor(mockLlm.Object);
        var governorResult = new InputGovernorResult(
            Intent: "TROUBLESHOOTING",
            Confidence: 0.95,
            Entities: new List<EntityInfo>
            {
                new EntityInfo("device", "ABC-500")
            },
            RequestedAttributes: new(),
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null
        );

        // Act
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "Why does the ABC-500 show error code 4?",
            governorResult,
            mockVectorStore.Object
        );

        // Assert
        Assert.NotNull(draftResponse);
        Assert.Contains("### Diagnostic Analysis", draftResponse);
        Assert.Contains("Input voltage drops below 18V under load", draftResponse);
        Assert.Contains("Measure terminal voltage under active load.", draftResponse);

        var diagnosticResult = workflowData as DiagnosticResult;
        Assert.NotNull(diagnosticResult);
        Assert.Single(diagnosticResult.Causes);
        Assert.Equal("Input voltage drops below 18V under load", diagnosticResult.Causes[0].Cause);
        Assert.Equal("SUPPORTED", diagnosticResult.Causes[0].Status);
        Assert.Equal("Measure voltage across terminals 1 and 2 with fan running at max speed.", diagnosticResult.Causes[0].Check);
        Assert.Equal(3, diagnosticResult.TroubleshootingSteps.Count);
        Assert.Equal("Verify mains power is present.", diagnosticResult.TroubleshootingSteps[0]);
    }

    [Fact]
    public async Task ComparisonWorkflow_WithEbmAxialFans_ShouldHighlightAirflowDirectionDifference()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.IsAny<string>(), true))
            .ReturnsAsync("""
            {
              "entities": {
                "A6E450AP0201": {
                  "name": "A6E450AP0201",
                  "attributes": {
                    "voltage": { "value": "230 VAC", "source": "Datasheet" }
                  }
                },
                "A6E450AP0202": {
                  "name": "A6E450AP0202",
                  "attributes": {
                    "voltage": { "value": "230 VAC", "source": "Datasheet" }
                  }
                }
              }
            }
            """);

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[] { new DocumentChunk("c1", "doc1", "A6E450 series specifications", 0) });

        var parser = new EbmProductCodeParser();
        var executor = new ComparisonWorkflowExecutor(mockLlm.Object, parser);
        var governorResult = new InputGovernorResult(
            Intent: "COMPARISON",
            Confidence: 0.99,
            Entities: new List<EntityInfo>
            {
                new EntityInfo("axial_fan", "A6E450AP0201"),
                new EntityInfo("axial_fan", "A6E450AP0202")
            },
            RequestedAttributes: new List<string> { "airflow_direction", "technology" },
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null,
            ParsedEbmProducts: new List<EbmProductInfo>
            {
                parser.Parse("A6E450AP0201"),
                parser.Parse("A6E450AP0202")
            }
        );

        // Act
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "Sammenlign A6E450AP0201 og A6E450AP0202",
            governorResult,
            mockVectorStore.Object
        );

        // Assert
        Assert.NotNull(draftResponse);
        Assert.Contains("Kritisk", draftResponse, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LUFTRETNING", draftResponse, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("A6E450AP0201", draftResponse);
        Assert.Contains("A6E450AP0202", draftResponse);

        var comparisonResult = workflowData as ComparisonResult;
        Assert.NotNull(comparisonResult);
        Assert.NotNull(comparisonResult.EbmEvaluation);
        Assert.False(comparisonResult.EbmEvaluation.IsDropInReplacement);
        Assert.NotEmpty(comparisonResult.EbmEvaluation.CriticalBlockers);
    }

    [Fact]
    public async Task CompatibilityWorkflow_WithOppositeAirflowAxialFans_ShouldSetIncompatibleWithAirflowBlocker()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.IsAny<string>(), true))
            .ReturnsAsync("""
            {
              "checks": [
                {
                  "dimension": "supply_voltage",
                  "source_value": "230 VAC",
                  "target_requirement": "230 VAC",
                  "status": "COMPATIBLE",
                  "reason": "Both are 230 VAC 1-phase."
                }
              ],
              "status": "COMPATIBLE",
              "reason": "Electrically matching."
            }
            """);

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[] { new DocumentChunk("c1", "doc1", "Datasheet for A6E450 fans", 0) });

        var parser = new EbmProductCodeParser();
        var executor = new CompatibilityWorkflowExecutor(mockLlm.Object, parser);
        var governorResult = new InputGovernorResult(
            Intent: "COMPATIBILITY",
            Confidence: 0.98,
            Entities: new List<EntityInfo>
            {
                new EntityInfo("axial_fan", "A6E450AP0201"),
                new EntityInfo("axial_fan", "A6E450AP0202")
            },
            RequestedAttributes: new List<string> { "airflow_direction" },
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null,
            ParsedEbmProducts: new List<EbmProductInfo>
            {
                parser.Parse("A6E450AP0201"),
                parser.Parse("A6E450AP0202")
            }
        );

        // Act
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "Kan A6E450AP0201 erstatte A6E450AP0202?",
            governorResult,
            mockVectorStore.Object
        );

        // Assert
        Assert.NotNull(draftResponse);
        var compatResult = workflowData as CompatibilityResult;
        Assert.NotNull(compatResult);
        Assert.Equal("INCOMPATIBLE", compatResult.Status);
        Assert.NotNull(compatResult.EbmEvaluation);
        Assert.False(compatResult.EbmEvaluation.IsDropInReplacement);
        Assert.Contains(compatResult.Checks, c => c.Dimension == "Airflow Direction" && c.Status == "INCOMPATIBLE");
    }

    [Fact]
    public async Task OverviewWorkflow_ShouldExtractAllModelsFromIndexedDocumentsAndCategorizeThem()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.IsAny<string>(), false))
            .ReturnsAsync("""
            ### ebm-papst Ventilator Oversigt
            
            Følgende modeller er tilgængelige i systemet:
            
            #### 1. Aksialventilatorer (Axial Fans)
            - **S4E315BS2035**: 4-polet 1-faset AC med beskyttelsesgitter, Ø315 mm (Kilde: Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf)
            
            #### 2. Centrifugalventilatorer & RadiPac (Centrifugal Fans)
            - **K3G560PC0401**: EC RadiPac modul i ramme, Ø560 mm (Kilde: Data_sheet_DA_-_K3G560PC0401_KM260717_.pdf)
            
            #### 3. Kompaktblæsere & DC-ventilatorer (Compact Fans)
            - **4114N/2H6PU** (9694300352): 119x119 mm kompakt DC blæser (Kilde: 9694300352_4114N_2H6PU_PDB_EN.PDF)
            """);

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.GetDocumentsAsync(It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new Document("doc1", "Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf", "/data/s4e.pdf", DateTime.UtcNow),
                new Document("doc2", "Data_sheet_DA_-_K3G560PC0401_KM260717_ (1).pdf", "/data/k3g.pdf", DateTime.UtcNow),
                new Document("doc3", "9694300352_4114N_2H6PU_PDB_EN.PDF", "/data/4114.pdf", DateTime.UtcNow)
            });

        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c1", "doc1", "S4E315 series axial fan", 0, "Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf"),
                new DocumentChunk("c2", "doc2", "K3G560 series centrifugal fan", 0, "Data_sheet_DA_-_K3G560PC0401_KM260717_ (1).pdf")
            });

        var parser = new EbmProductCodeParser();
        var executor = new OverviewWorkflowExecutor(mockLlm.Object, parser);
        var governorResult = new InputGovernorResult(
            Intent: "OVERVIEW",
            Confidence: 0.95,
            Entities: new(),
            RequestedAttributes: new(),
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null
        );

        // Act
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "What ventilators are there?",
            governorResult,
            mockVectorStore.Object
        );

        // Assert
        Assert.NotNull(draftResponse);
        Assert.StartsWith("### ebm-papst Ventilator and Product Overview", draftResponse);
        Assert.Contains("S4E315BS2035", draftResponse);
        Assert.Contains("K3G560PC0401", draftResponse);
        Assert.Contains("4114N", draftResponse);

        // Verify that the English query outputs strictly English headers, technology and airflow descriptions
        Assert.Contains("Axial Fans", draftResponse);
        Assert.Contains("Centrifugal Fans & RadiPac", draftResponse);
        Assert.Contains("Compact & DC Fans", draftResponse);
        Assert.Contains("*(Source:", draftResponse);
        Assert.DoesNotContain("*(Kilde:", draftResponse);
        Assert.DoesNotContain("Elektronisk DC", draftResponse);
        Assert.DoesNotContain("Luftstrøm over ribber", draftResponse);
        Assert.DoesNotContain("Se specifik montage i datablad", draftResponse);

        var catalogResult = workflowData as CatalogOverviewResult;
        Assert.NotNull(catalogResult);
        Assert.True(catalogResult.TotalModels >= 3);
        Assert.True(catalogResult.Categories.ContainsKey("Aksialventilatorer (Axial Fans)"));
        Assert.True(catalogResult.Categories.ContainsKey("Centrifugalventilatorer & RadiPac (Centrifugal Fans)"));
        Assert.True(catalogResult.Categories.ContainsKey("Kompaktblæsere & DC-ventilatorer (Compact Fans)"));

        // Verify that LLM draft generation was completely eliminated for Overview workflow
        mockLlm.Verify(x => x.GenerateCompletionAsync(It.IsAny<string>(), false), Times.Never);
    }

    [Fact]
    public async Task OverviewWorkflow_WithDanishQuery_ProducesDanishCatalog()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        var mockVectorStore = new Mock<IVectorStore>();

        mockVectorStore.Setup(x => x.GetDocumentsAsync(It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new Document("doc1", "Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf", "/data/s4e.pdf", DateTime.UtcNow),
                new Document("doc2", "Data_sheet_DA_-_K3G560PC0401_KM260717_ (1).pdf", "/data/k3g.pdf", DateTime.UtcNow),
                new Document("doc3", "9694300352_4114N_2H6PU_PDB_EN.PDF", "/data/4114.pdf", DateTime.UtcNow)
            });

        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c1", "doc1", "S4E315 series axial fan", 0, "Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf")
            });

        var parser = new EbmProductCodeParser();
        var executor = new OverviewWorkflowExecutor(mockLlm.Object, parser);
        var governorResult = new InputGovernorResult(
            Intent: "OVERVIEW",
            Confidence: 0.95,
            Entities: new(),
            RequestedAttributes: new(),
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null
        );

        // Act
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "Hvilke ventilatorer findes der?",
            governorResult,
            mockVectorStore.Object
        );

        // Assert
        Assert.NotNull(draftResponse);
        Assert.StartsWith("### ebm-papst Ventilator- og Produktoversigt", draftResponse);
        Assert.Contains("S4E315BS2035", draftResponse);
        Assert.Contains("K3G560PC0401", draftResponse);
        Assert.Contains("4114N", draftResponse);
        Assert.Contains("Aksialventilatorer (Axial Fans)", draftResponse);
        Assert.Contains("*(Kilde:", draftResponse);
    }

    [Fact]
    public async Task OverviewWorkflow_WithDanishCatalogQuery_ProducesDanishCatalog()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        var mockVectorStore = new Mock<IVectorStore>();

        mockVectorStore.Setup(x => x.GetDocumentsAsync(It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new Document("doc1", "Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf", "/data/s4e.pdf", DateTime.UtcNow),
                new Document("doc2", "Data_sheet_DA_-_K3G560PC0401_KM260717_ (1).pdf", "/data/k3g.pdf", DateTime.UtcNow),
                new Document("doc3", "9694300352_4114N_2H6PU_PDB_EN.PDF", "/data/4114.pdf", DateTime.UtcNow)
            });

        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c1", "doc1", "S4E315 series axial fan", 0, "Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf")
            });

        var parser = new EbmProductCodeParser();
        var executor = new OverviewWorkflowExecutor(mockLlm.Object, parser);
        var governorResult = new InputGovernorResult(
            Intent: "OVERVIEW",
            Confidence: 0.95,
            Entities: new(),
            RequestedAttributes: new(),
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null
        );

        // Act - this exact user question with "katalog" and "kompaktventilatorer"
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "kan du finde et link til et katalog med kompaktventilatorer",
            governorResult,
            mockVectorStore.Object
        );

        // Assert - must produce Danish overview heading, NOT German
        Assert.NotNull(draftResponse);
        Assert.StartsWith("### ebm-papst Ventilator- og Produktoversigt", draftResponse);
        Assert.DoesNotContain("Ventilator- und Produktübersicht", draftResponse);
        Assert.DoesNotContain("Das System indexiert derzeit", draftResponse);
        Assert.Contains("Systemet indeholder", draftResponse);
    }

    [Fact]
    public async Task OverviewWorkflow_WithGermanQuery_ProducesGermanCatalog()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        var mockVectorStore = new Mock<IVectorStore>();

        mockVectorStore.Setup(x => x.GetDocumentsAsync(It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new Document("doc1", "Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf", "/data/s4e.pdf", DateTime.UtcNow),
                new Document("doc2", "Data_sheet_DA_-_K3G560PC0401_KM260717_ (1).pdf", "/data/k3g.pdf", DateTime.UtcNow),
                new Document("doc3", "9694300352_4114N_2H6PU_PDB_EN.PDF", "/data/4114.pdf", DateTime.UtcNow)
            });

        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c1", "doc1", "S4E315 series axial fan", 0, "Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf")
            });

        var parser = new EbmProductCodeParser();
        var executor = new OverviewWorkflowExecutor(mockLlm.Object, parser);
        var governorResult = new InputGovernorResult(
            Intent: "OVERVIEW",
            Confidence: 0.95,
            Entities: new(),
            RequestedAttributes: new(),
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null
        );

        // Act
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "Welche Modelle und Ventilatoren gibt es?",
            governorResult,
            mockVectorStore.Object
        );

        // Assert
        Assert.NotNull(draftResponse);
        Assert.StartsWith("### ebm-papst Ventilator- und Produktübersicht", draftResponse);
        Assert.Contains("S4E315BS2035", draftResponse);
        Assert.Contains("K3G560PC0401", draftResponse);
        Assert.Contains("4114N", draftResponse);
        Assert.Contains("Axialventilatoren", draftResponse);
        Assert.Contains("Radialventilatoren & RadiPac", draftResponse);
        Assert.Contains("Kompaktlüfter & DC-Ventilatoren", draftResponse);
        Assert.Contains("*(Quelle:", draftResponse);
        Assert.DoesNotContain("*(Kilde:", draftResponse);
        Assert.DoesNotContain("*(Source:", draftResponse);
    }

    [Fact]
    public async Task CompatibilityWorkflow_WithSingleProduct_OpenReplacementQuery_ShouldProduceConcreteRecommendations()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        mockLlm.Setup(x => x.GenerateCompletionAsync(It.IsAny<string>(), false))
            .ReturnsAsync("""
            ### Erstatningsforslag for A3G910-AO83-90
            
            A3G910-AO83-90 er en Ø910 mm EC-aksialventilator grundmodel med **Luftretning A** (lige slutciffer 90).
            
            #### Anbefalede erstatningsmodeller fra ebm-papst sortimentet:
            - **S3G910...**: Samme Ø910 mm EC aksialventilator monteret med **beskyttelsesgitter**.
            - **W3G910...**: Samme Ø910 mm EC aksialventilator monteret i **vægring**.
            
            #### Kritiske krav:
            - **Luftretning**: Erstatningsmodellen SKAL have et **lige slutciffer** (f.eks. ..02, ..04, ..90) for at sikre Luftretning A.
            """);

        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.GetDocumentsAsync(It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new Document("doc1", "Data_sheet_US_-_A3G910AO8390_KM274579_.pdf", "/data/a3g910.pdf", DateTime.UtcNow),
                new Document("doc2", "Data_sheet_US_-_S4E315BS2035_VNA0315H4MGZ_KM312852_.pdf", "/data/s4e315.pdf", DateTime.UtcNow)
            });

        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c1", "doc1", "A3G910-AO83-90 axial fan specifications 910mm", 0)
            });

        var parser = new EbmProductCodeParser();
        var executor = new CompatibilityWorkflowExecutor(mockLlm.Object, parser);
        var governorResult = new InputGovernorResult(
            Intent: "COMPATIBILITY",
            Confidence: 0.98,
            Entities: new List<EntityInfo>
            {
                new EntityInfo("axial_fan", "A3G910-AO83-90")
            },
            RequestedAttributes: new List<string> { "airflow_direction", "technology", "diameter" },
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null,
            ParsedEbmProducts: new List<EbmProductInfo>
            {
                parser.Parse("A3G910-AO83-90")
            }
        );

        // Act
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "hvilken ventilator kan jeg erstatte en A3G910-AO83-90 med?",
            governorResult,
            mockVectorStore.Object
        );

        // Assert
        Assert.NotNull(draftResponse);
        Assert.Contains("S3G910", draftResponse);
        Assert.Contains("W3G910", draftResponse);
        Assert.Contains("Luftretning A", draftResponse);

        var compatResult = workflowData as CompatibilityResult;
        Assert.NotNull(compatResult);
        Assert.NotNull(compatResult.ReplacementAnalysis);
        Assert.Equal("A3G910AO8390", compatResult.ReplacementAnalysis.SourceProduct.CleanCode);
        Assert.Contains(compatResult.ReplacementAnalysis.TheoreticalPatterns, p => p.SuggestedModelOrPrefix.StartsWith("S3G910"));
        Assert.Contains(compatResult.ReplacementAnalysis.TheoreticalPatterns, p => p.SuggestedModelOrPrefix.StartsWith("W3G910"));

        // Verify that LLM draft generation was completely eliminated (0 LLM round-trips for draft generation)
        mockLlm.Verify(x => x.GenerateCompletionAsync(It.IsAny<string>(), false), Times.Never);
    }

    [Fact]
    public async Task CompatibilityWorkflow_WithK3G280PR04I2_ShouldFeature8300100757AsDirectMatch()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.GetDocumentsAsync(It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new Document("docPR", "Art_K3G280PR04I2-Doc_10124475.pdf", "/uploads/Art_K3G280PR04I2-Doc_10124475.pdf", DateTime.UtcNow,
                    ProductCode: "K3G280PR04I2", Phase: "1~", NominalVoltage: "230 VAC", PowerWatts: 750, DiameterMm: 280),
                new Document("doc8300", "473fb476-dd32-4bb7-a181-804a5953d421_Art_8300100757-Doc_10290144.pdf", "/uploads/473fb476-dd32-4bb7-a181-804a5953d421_Art_8300100757-Doc_10290144.pdf", DateTime.UtcNow,
                    ProductCode: "8300100757", Phase: "1~", NominalVoltage: "230 VAC", PowerWatts: 800, DiameterMm: 280),
                new Document("docRR", "Art_K3G280RR04I2-Doc_9839158.pdf", "/uploads/Art_K3G280RR04I2-Doc_9839158.pdf", DateTime.UtcNow,
                    ProductCode: "K3G280RR04I2", Phase: "1~", NominalVoltage: "230 VAC", PowerWatts: 660, DiameterMm: 280)
            });

        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("cPR", "docPR", "K3G280-PR04-I2 RadiPac 750W 2400 m3/h 665 Pa 3000 rpm", 0, "Art_K3G280PR04I2-Doc_10124475.pdf"),
                new DocumentChunk("cRR", "docRR", "K3G280-RR04-I2 RadiCal 660W 2100 m3/h 682 Pa 2900 rpm", 0, "Art_K3G280RR04I2-Doc_9839158.pdf"),
                new DocumentChunk("c8300", "doc8300", "Item 8300100757 VBH0280CSPFS 1~ 230 VAC 800W 3640 min-1 2485 m3/h", 0, "473fb476-dd32-4bb7-a181-804a5953d421_Art_8300100757-Doc_10290144.pdf")
            });

        var parser = new EbmProductCodeParser();
        var executor = new CompatibilityWorkflowExecutor(mockLlm.Object, parser);
        var sourceProduct = parser.Parse("K3G280PR04I2");
        var governorResult = new InputGovernorResult(
            Intent: "COMPATIBILITY",
            Confidence: 0.98,
            Entities: new List<EntityInfo> { new EntityInfo("centrifugal_fan", "K3G280PR04I2") },
            RequestedAttributes: new List<string> { "voltage", "power", "diameter" },
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null,
            ParsedEbmProducts: new List<EbmProductInfo> { sourceProduct }
        );

        // Act
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "en erstatning til type K3G280PR04I2",
            governorResult,
            mockVectorStore.Object
        );

        // Assert
        Assert.NotNull(draftResponse);
        Assert.Contains("8300100757", draftResponse);
        Assert.Contains("Direkte erstatningsmodeller i databasen", draftResponse);

        var compatResult = workflowData as CompatibilityResult;
        Assert.NotNull(compatResult);
        Assert.NotNull(compatResult.ReplacementAnalysis);
        Assert.Equal("COMPATIBLE", compatResult.Status);
        Assert.Contains(compatResult.ReplacementAnalysis.MatchedDatabaseCandidates, m => m.CleanCode.Contains("8300100757"));
        Assert.DoesNotContain(compatResult.ReplacementAnalysis.MatchedDatabaseCandidates, m => m.CleanCode.Contains("RR04"));
        Assert.Contains(contextChunks, c => c.DocumentId == "doc8300" || c.Text.Contains("8300100757"));
    }

    [Fact]
    public async Task CompatibilityWorkflow_WithMultiple8300Candidates_ShouldRankClosestWattageFirstAndIncludeDatasheets()
    {
        // GIVEN a source fan K3G280PR04I2 (750W) and multiple 280mm 230V candidates in database (8300101737 at 500W, 8300101712 at 170W, 8300100757 at 800W):
        var mockLlm = new Mock<ILlmService>();
        var mockVectorStore = new Mock<IVectorStore>();
        mockVectorStore.Setup(x => x.GetDocumentsAsync(It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new Document("docPR", "Art_K3G280PR04I2-Doc_10124475.pdf", "/uploads/Art_K3G280PR04I2-Doc_10124475.pdf", DateTime.UtcNow,
                    ProductCode: "K3G280PR04I2", Phase: "1~", NominalVoltage: "230 VAC", PowerWatts: 750, DiameterMm: 280),
                new Document("doc1737", "Art_8300101737-Doc_10012242.pdf", "/uploads/Art_8300101737-Doc_10012242.pdf", DateTime.UtcNow,
                    ProductCode: "8300101737", Phase: "1~", NominalVoltage: "230 VAC", PowerWatts: 500, DiameterMm: 280),
                new Document("doc1712", "Art_8300101712-Doc_10048252.pdf", "/uploads/Art_8300101712-Doc_10048252.pdf", DateTime.UtcNow,
                    ProductCode: "8300101712", Phase: "1~", NominalVoltage: "230 VAC", PowerWatts: 170, DiameterMm: 280),
                new Document("doc8300", "473fb476-dd32-4bb7-a181-804a5953d421_Art_8300100757-Doc_10290144.pdf", "/uploads/473fb476-dd32-4bb7-a181-804a5953d421_Art_8300100757-Doc_10290144.pdf", DateTime.UtcNow,
                    ProductCode: "8300100757", Phase: "1~", NominalVoltage: "230 VAC", PowerWatts: 800, DiameterMm: 280)
            });

        mockVectorStore.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync(new[]
            {
                new DocumentChunk("c8300", "doc8300", "Item 8300100757 VBH0280CSPFS 1~ 230 VAC 800W 3640 min-1 2485 m3/h", 0, "Art_8300100757-Doc_10290144.pdf"),
                new DocumentChunk("c1737", "doc1737", "Item 8300101737 VBS0280RSPGZ 1~ 230 VAC 500W 2700 min-1 2000 m3/h", 0, "Art_8300101737-Doc_10012242.pdf"),
                new DocumentChunk("c1712", "doc1712", "Item 8300101712 VBS0280SSNDS 1~ 230 VAC 170W 2000 min-1 1630 m3/h", 0, "Art_8300101712-Doc_10048252.pdf")
            });

        var parser = new EbmProductCodeParser();
        var executor = new CompatibilityWorkflowExecutor(mockLlm.Object, parser);
        var sourceProduct = parser.Parse("K3G280PR04I2");
        var governorResult = new InputGovernorResult(
            Intent: "COMPATIBILITY",
            Confidence: 0.98,
            Entities: new List<EntityInfo> { new EntityInfo("centrifugal_fan", "K3G280PR04I2") },
            RequestedAttributes: new List<string> { "voltage", "power", "diameter" },
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null,
            ParsedEbmProducts: new List<EbmProductInfo> { sourceProduct }
        );

        // WHEN executing the compatibility workflow:
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(
            "en erstatning til type K3G280PR04I2",
            governorResult,
            mockVectorStore.Object
        );

        // THEN 8300100757 (800W, delta 50W) MUST be ranked ahead of 8300101737 (500W) and 8300101712 (170W):
        var compatResult = workflowData as CompatibilityResult;
        Assert.NotNull(compatResult);
        Assert.NotNull(compatResult.ReplacementAnalysis);
        Assert.True(compatResult.ReplacementAnalysis.MatchedDatabaseCandidates.Count >= 3);
        Assert.Equal("8300100757", compatResult.ReplacementAnalysis.MatchedDatabaseCandidates[0].CleanCode);
        Assert.Contains(contextChunks, c => c.DocumentId == "doc8300" || c.FileName != null && c.FileName.Contains("8300100757"));
    }

    [Fact]
    public async Task GreetingWorkflow_UsesExactEbmPapstCasing()
    {
        // Arrange
        var executor = new GreetingWorkflowExecutor();
        var govResult = new InputGovernorResult("GREETING", 1.0, new List<EntityInfo>(), new List<string>(), new List<string>(), false, null);

        // Act
        var (danishResponse, _, _) = await executor.ExecuteAsync("Hej", govResult, null!);
        var (englishResponse, _, _) = await executor.ExecuteAsync("Hello", govResult, null!);

        // Assert
        Assert.Contains("ebm-papst", danishResponse);
        Assert.DoesNotContain("EBM-Papst", danishResponse);
        Assert.Contains("ebm-papst", englishResponse);
        Assert.DoesNotContain("EBM-Papst", englishResponse);
    }

    [Fact]
    public async Task CompatibilityWorkflow_WhenOppositeAirflowQuery_RetrievesDirectOppositeVariantDocument()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        var parser = new EbmProductCodeParser();
        var mockVectorStore = new Mock<IVectorStore>();
        var mockRepo = new Mock<IDocumentRepository>();

        var sourceDoc = new Document(
            Id: "doc_10123935",
            FileName: "Art_A4E300AS7201-Doc_10123935.pdf",
            FilePath: "/uploads/Art_A4E300AS7201-Doc_10123935.pdf",
            UploadedAt: DateTime.UtcNow,
            Status: DocumentStatus.Processed,
            Language: "en",
            ArticleId: "A4E300AS7201",
            ProductCode: "A4E300AS7201",
            DiameterMm: 300
        );

        var oppositeDoc = new Document(
            Id: "doc_6953450",
            FileName: "Art_A4E300AS7202-Doc_6953450.pdf",
            FilePath: "/uploads/Art_A4E300AS7202-Doc_6953450.pdf",
            UploadedAt: DateTime.UtcNow,
            Status: DocumentStatus.Processed,
            Language: "da",
            ArticleId: "A4E300AS7202",
            ProductCode: "A4E300AS7202",
            DiameterMm: 300
        );

        var unrelatedOppositeDoc1 = new Document(
            Id: "doc_2721103",
            FileName: "Art_W4S300CA0201-Doc_2721103.pdf",
            FilePath: "/uploads/Art_W4S300CA0201-Doc_2721103.pdf",
            UploadedAt: DateTime.UtcNow,
            Status: DocumentStatus.Processed,
            Language: "en",
            ArticleId: "W4S300CA0201",
            ProductCode: "W4S300CA0201",
            DiameterMm: 300
        );

        var unrelatedOppositeDoc2 = new Document(
            Id: "doc_2571445",
            FileName: "Art_S4S300CA0207-Doc_2571445.pdf",
            FilePath: "/uploads/Art_S4S300CA0207-Doc_2571445.pdf",
            UploadedAt: DateTime.UtcNow,
            Status: DocumentStatus.Processed,
            Language: "en",
            ArticleId: "S4S300CA0207",
            ProductCode: "S4S300CA0207",
            DiameterMm: 300
        );

        mockRepo.Setup(r => r.GetAllDocumentsAsync())
            .ReturnsAsync(new List<Document> { sourceDoc, unrelatedOppositeDoc1, unrelatedOppositeDoc2, oppositeDoc });

        mockVectorStore.Setup(v => v.GetDocumentsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Document> { sourceDoc, unrelatedOppositeDoc1, unrelatedOppositeDoc2, oppositeDoc });

        mockVectorStore.Setup(v => v.GetChunksByDocumentAndIndicesAsync(It.IsAny<string>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string docId, IEnumerable<int> indices, CancellationToken token) =>
            {
                return indices.Select(i => new DocumentChunk($"{docId}_c{i}", docId, $"Chunk {i} for {docId}", i)).ToList();
            });

        mockVectorStore.Setup(v => v.GetAllChunksByDocumentIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string docId, CancellationToken token) =>
            {
                return new List<DocumentChunk> { new($"{docId}_c0", docId, $"Chunk 0 for {docId}", 0) };
            });

        mockVectorStore.Setup(v => v.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DocumentChunk>());

        TechnicalRagOrchestrator.InvalidateQueryCache();
        var executor = new CompatibilityWorkflowExecutor(mockLlm.Object, parser, mockRepo.Object);
        var sourceProduct = parser.Parse("A4E300AS7201");
        var governorResult = new InputGovernorResult(
            Intent: "COMPATIBILITY",
            Confidence: 0.98,
            Entities: new List<EntityInfo> { new EntityInfo("fan", "A4E300AS7201") },
            RequestedAttributes: new List<string> { "airflow" },
            Constraints: new(),
            ClarificationRequired: false,
            ClarificationReason: null,
            ParsedEbmProducts: new List<EbmProductInfo> { sourceProduct }
        );

        // Act
        var (draft, chunks, data) = await executor.ExecuteAsync(
            "hvilken ventilator har modsat luftretning i forhold til A4E300AS7201",
            governorResult,
            mockVectorStore.Object
        );

        // Assert: The direct opposite model A4E300AS7202 MUST be in chunks!
        Assert.Contains(chunks, c => c.DocumentId == "doc_6953450" || (c.FileName != null && c.FileName.Contains("A4E300AS7202")));
    }

    [Fact]
    public async Task AnswerComposer_PromptIncludesExactEbmPapstCasingInstruction()
    {
        // Arrange
        var mockLlm = new Mock<ILlmService>();
        string capturedPrompt = "";
        mockLlm.Setup(m => m.GenerateCompletionAsync(It.IsAny<string>(), false))
            .Callback<string, bool>((p, _) => capturedPrompt = p)
            .ReturnsAsync("Svar");

        var composer = new AnswerComposer(mockLlm.Object);
        var govResult = new InputGovernorResult("SPEC_LOOKUP", 1.0, new List<EntityInfo>(), new List<string>(), new List<string>(), false, null);

        // Act
        await composer.ComposeAnswerAsync("Spænding?", govResult, new List<EvidenceClaim>(), new List<DocumentChunk>(), "");

        // Assert
        Assert.Contains("\"ebm-papst\"", capturedPrompt);
        Assert.Contains("MUST ALWAYS be spelled with this exact casing (\"ebm-papst\", all lowercase)", capturedPrompt);
    }
}
