using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DocumentRagSystem.Core.Interfaces;
using DocumentRagSystem.Core.Models;
using DocumentRagSystem.Core.Services;
using DocumentRagSystem.Infrastructure.Llm;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using Xunit;

namespace DocumentRagSystem.UnitTests;

public class PromptTemplateCachingTests
{
    [Fact]
    public async Task answerComposer_whenInvoked_passesStaticInstructionsViaSystemInstructionField()
    {
        // GIVEN a mocked ILlmClient expecting LlmRequest with separate SystemInstruction:
        var mockLlmClient = new Mock<ILlmClient>();
        LlmRequest? capturedRequest = null;

        mockLlmClient
            .Setup(c => c.GenerateTextAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
            .Callback<LlmRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(new LlmTextResult("Test answer", new LlmExecutionMetadata("Mock", "mock-model", 100, 10, 10, true, 1)));

        var composer = new AnswerComposer(mockLlmClient.Object);
        var govResult = new InputGovernorResult("SPEC_LOOKUP", 1.0, new List<EntityInfo>(), new List<string>(), new List<string>(), false, null);
        var chunks = new List<DocumentChunk>
        {
            new("1", "doc1", "400V 5000W", 0, "Art_K3G560PC0401.pdf")
        };

        // WHEN ComposeAnswerAsync is called:
        await composer.ComposeAnswerAsync("Er K3G560PC0401 kompatibel med 400V?", govResult, new List<EvidenceClaim>(), chunks);

        // THEN the static instructions are placed in SystemInstruction, not bloated into the user message:
        capturedRequest.Should().NotBeNull();
        capturedRequest!.SystemInstruction.Should().NotBeNullOrWhiteSpace();
        capturedRequest.SystemInstruction.Should().Contain("You are the Answer Composer");
        capturedRequest.SystemInstruction.Should().Contain("DANISH LANGUAGE PURITY");
        capturedRequest.SystemInstruction.Should().Contain("\"ebm-papst\"");

        // AND the user prompt contains only the dynamic question, intent, and context chunks:
        capturedRequest.Messages.Should().Contain(m => m.Role == "user");
        var userMsg = capturedRequest.Messages.Single(m => m.Role == "user");
        userMsg.Content.Should().Contain("User Question:");
        userMsg.Content.Should().Contain("Er K3G560PC0401 kompatibel med 400V?");
        userMsg.Content.Should().NotContain("You are the Answer Composer");
    }

    [Fact]
    public async Task geminiLlmClient_whenSystemInstructionProvided_sendsNativeSystemInstructionInJsonPayload()
    {
        // GIVEN a mock HttpMessageHandler capturing the outbound JSON request to Gemini:
        string capturedJsonBody = string.Empty;
        var handlerMock = new Mock<HttpMessageHandler>();

        handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>(async (request, _) =>
            {
                if (request.Content != null)
                {
                    capturedJsonBody = await request.Content.ReadAsStringAsync();
                }
            })
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("""
                {
                  "candidates": [
                    {
                      "content": {
                        "parts": [
                          { "text": "Ja, K3G560-PC04-01 er kompatibel med 400V." }
                        ]
                      }
                    }
                  ],
                  "usageMetadata": {
                    "promptTokenCount": 150,
                    "candidatesTokenCount": 25
                  }
                }
                """)
            });

        var httpClient = new HttpClient(handlerMock.Object);
        var geminiClient = new GeminiLlmClient(
            apiKey: "test-fake-key",
            model: "gemini-3.6-flash",
            fastModel: "gemini-3.6-flash",
            httpClient: httpClient,
            logger: NullLogger<GeminiLlmClient>.Instance);

        var request = LlmRequest.FromPrompt(
            prompt: "User Question: 400V?",
            requireJson: false,
            systemInstruction: "You are the Answer Composer static instructions.");

        // WHEN GenerateTextAsync is executed:
        var result = await geminiClient.GenerateTextAsync(request);

        // THEN the payload sent to Google contains the native system_instruction object:
        result.Content.Should().Be("Ja, K3G560-PC04-01 er kompatibel med 400V.");
        capturedJsonBody.Should().NotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(capturedJsonBody);
        var root = doc.RootElement;

        // Verify native system_instruction is present
        root.TryGetProperty("system_instruction", out var sysProp).Should().BeTrue();
        sysProp.GetProperty("parts")[0].GetProperty("text").GetString().Should().Be("You are the Answer Composer static instructions.");

        // Verify user content only has the prompt without prepended system instructions
        root.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString().Should().Be("User Question: 400V?");
    }
}
