using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DocumentRagSystem.Core.Interfaces;
using DocumentRagSystem.Core.Models;
using Microsoft.Extensions.Logging;

namespace DocumentRagSystem.Core.Services;

public interface ITechnicalRagOrchestrator
{
    Task<(string FinalAnswer, List<DocumentChunk> ContextChunks, ExecutionTrace Trace)> ProcessQueryAsync(
        string question,
        IVectorStore vectorStore
    );

    Task<(string FinalAnswer, List<DocumentChunk> ContextChunks, ExecutionTrace Trace)> ProcessQueryAsync(
        string question,
        IVectorStore vectorStore,
        string? conversationId,
        ConversationState? initialConversationState = null
    );

    async IAsyncEnumerable<OrchestrationStreamEvent> ProcessQueryStreamAsync(
        string question,
        IVectorStore vectorStore,
        string? conversationId,
        ConversationState? initialConversationState = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var (finalAnswer, chunks, trace) = await ProcessQueryAsync(question, vectorStore, conversationId, initialConversationState);
        yield return new OrchestrationStreamEvent("citations", null, chunks, trace.ConversationStateAfter?.ConversationId ?? conversationId);
        yield return new OrchestrationStreamEvent("chunk", finalAnswer);
        yield return new OrchestrationStreamEvent("done", null, chunks, trace.ConversationStateAfter?.ConversationId ?? conversationId, trace);
    }
}

public class TechnicalRagOrchestrator : ITechnicalRagOrchestrator
{
    private sealed record QueryCacheEntry(
        string Answer,
        List<DocumentChunk> Chunks,
        ExecutionTrace Trace,
        DateTime CachedAt
    );
    private static readonly ConcurrentDictionary<string, QueryCacheEntry> _queryResponseCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private const int MaxCacheSize = 5000;
    private static long _cacheGeneration = 0;

    public static void InvalidateQueryCache()
    {
        Interlocked.Increment(ref _cacheGeneration);
        _queryResponseCache.Clear();
        CatalogCacheHelper.Invalidate();
    }

    private readonly IInputGovernor _inputGovernor;
    private readonly IWorkflowRouter _workflowRouter;
    private readonly IEvidenceEvaluator _evidenceEvaluator;
    private readonly IAnswerComposer _answerComposer;
    private readonly IOutputGovernor _outputGovernor;
    private readonly ILlmClient _llmClient;
    private readonly ILlmService _llmService;
    private readonly IConversationalQueryRefiner _queryRefiner;
    private readonly IConversationStateStore _stateStore;
    private readonly IContextExpander _contextExpander;
    private readonly IDocumentRepository? _documentRepository;
    private readonly IFullTextSearchStore? _ftsStore;
    private readonly IEbmProductCodeParser _ebmParser;
    private readonly ILogger<TechnicalRagOrchestrator>? _logger;

    // Workflow executors dictionary
    private readonly Dictionary<WorkflowType, IWorkflowExecutor> _executors;

    public int MaxRetrievalIterations { get; set; } = 3;
    public int MaxRegenerationAttempts { get; set; } = 2;

    public TechnicalRagOrchestrator(
        IInputGovernor inputGovernor,
        IWorkflowRouter workflowRouter,
        IEvidenceEvaluator evidenceEvaluator,
        IAnswerComposer answerComposer,
        IOutputGovernor outputGovernor,
        ILlmClient llmClient,
        IEbmProductCodeParser? ebmParser = null,
        IConversationalQueryRefiner? queryRefiner = null,
        IConversationStateStore? stateStore = null,
        IDocumentRepository? documentRepository = null,
        IContextExpander? contextExpander = null,
        ILogger<TechnicalRagOrchestrator>? logger = null,
        IFullTextSearchStore? ftsStore = null
    )
    {
        _inputGovernor = inputGovernor ?? throw new ArgumentNullException(nameof(inputGovernor));
        _workflowRouter = workflowRouter ?? throw new ArgumentNullException(nameof(workflowRouter));
        _evidenceEvaluator = evidenceEvaluator ?? throw new ArgumentNullException(nameof(evidenceEvaluator));
        _answerComposer = answerComposer ?? throw new ArgumentNullException(nameof(answerComposer));
        _outputGovernor = outputGovernor ?? throw new ArgumentNullException(nameof(outputGovernor));
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _llmService = new LlmClientToServiceAdapter(llmClient);
        _contextExpander = contextExpander ?? new ContextExpander();
        _documentRepository = documentRepository;
        _logger = logger;
        _ftsStore = ftsStore;

        var parser = ebmParser ?? new EbmProductCodeParser();
        _ebmParser = parser;
        _queryRefiner = queryRefiner ?? new ConversationalQueryRefiner(llmClient, parser);
        _stateStore = stateStore ?? new InMemoryConversationStateStore();

        _executors = new Dictionary<WorkflowType, IWorkflowExecutor>
        {
            { WorkflowType.SimpleRag, new SimpleWorkflowExecutor(_llmService) },
            { WorkflowType.Comparison, new ComparisonWorkflowExecutor(_llmService, parser) },
            { WorkflowType.Compatibility, new CompatibilityWorkflowExecutor(_llmService, parser, documentRepository) },
            { WorkflowType.Diagnostic, new DiagnosticWorkflowExecutor(_llmService) },
            { WorkflowType.Calculation, new CalculationWorkflowExecutor(_llmService) },
            { WorkflowType.Design, new DesignWorkflowExecutor(_llmService) },
            { WorkflowType.Clarification, new ClarificationWorkflowExecutor(_llmService) },
            { WorkflowType.Overview, new OverviewWorkflowExecutor(_llmService, parser, documentRepository) },
            { WorkflowType.Greeting, new GreetingWorkflowExecutor(_llmService) }
        };
    }

    public TechnicalRagOrchestrator(
        IInputGovernor inputGovernor,
        IWorkflowRouter workflowRouter,
        IEvidenceEvaluator evidenceEvaluator,
        IAnswerComposer answerComposer,
        IOutputGovernor outputGovernor,
        ILlmClientResolver resolver,
        IEbmProductCodeParser? ebmParser = null,
        IConversationalQueryRefiner? queryRefiner = null,
        IConversationStateStore? stateStore = null,
        IDocumentRepository? documentRepository = null,
        IContextExpander? contextExpander = null,
        ILogger<TechnicalRagOrchestrator>? logger = null,
        IFullTextSearchStore? ftsStore = null
    )
        : this(
            inputGovernor,
            workflowRouter,
            evidenceEvaluator,
            answerComposer,
            outputGovernor,
            resolver?.Resolve(LlmPurpose.Workflow) ?? throw new ArgumentNullException(nameof(resolver)),
            ebmParser,
            queryRefiner,
            stateStore,
            documentRepository,
            contextExpander,
            logger,
            ftsStore)
    {
    }

    public TechnicalRagOrchestrator(
        IInputGovernor inputGovernor,
        IWorkflowRouter workflowRouter,
        IEvidenceEvaluator evidenceEvaluator,
        IAnswerComposer answerComposer,
        IOutputGovernor outputGovernor,
        ILlmService llmService,
        IEbmProductCodeParser? ebmParser = null,
        IConversationalQueryRefiner? queryRefiner = null,
        IConversationStateStore? stateStore = null,
        IDocumentRepository? documentRepository = null,
        IContextExpander? contextExpander = null,
        ILogger<TechnicalRagOrchestrator>? logger = null
    )
        : this(
            inputGovernor,
            workflowRouter,
            evidenceEvaluator,
            answerComposer,
            outputGovernor,
            new LlmServiceToClientAdapter(llmService),
            ebmParser,
            queryRefiner,
            stateStore,
            documentRepository,
            contextExpander,
            logger)
    {
    }

    public Task<(string FinalAnswer, List<DocumentChunk> ContextChunks, ExecutionTrace Trace)> ProcessQueryAsync(
        string question,
        IVectorStore vectorStore
    )
    {
        return ProcessQueryAsync(question, vectorStore, null, null);
    }

    public async Task<(string FinalAnswer, List<DocumentChunk> ContextChunks, ExecutionTrace Trace)> ProcessQueryAsync(
        string question,
        IVectorStore vectorStore,
        string? conversationId,
        ConversationState? initialConversationState = null
    )
    {
        if (string.IsNullOrWhiteSpace(question))
            throw new ArgumentNullException(nameof(question));

        var totalStopwatch = Stopwatch.StartNew();
        var stageStopwatch = Stopwatch.StartNew();
        var timings = new Dictionary<string, long>();
        var promptTraces = new List<PromptTrace>();
        var queryGeneration = Interlocked.Read(ref _cacheGeneration);

        var effectiveConvId = conversationId ?? initialConversationState?.ConversationId ?? Guid.NewGuid().ToString();
        _logger?.LogInformation("Starting RAG query processing for question: \"{Question}\" (ConversationId: {ConversationId})", question, effectiveConvId);

        // 0. Speculatively initiate initial hybrid/vector search in parallel with conversation state loading and query refinement
        var rawImmediateProducts = _ebmParser.ExtractProductsFromText(question);
        var rawProductCodes = rawImmediateProducts.Select(p => p.CleanCode).Distinct().ToList();

        Task<IEnumerable<DocumentChunk>>? speculativeSearchTask = null;
        if ((rawProductCodes.Count > 0 && _documentRepository != null) || _ftsStore != null)
        {
            speculativeSearchTask = PerformHybridSearchAsync(question, rawProductCodes, vectorStore, _documentRepository);
        }
        else
        {
            speculativeSearchTask = vectorStore.SearchAsync(question);
        }

        // 1. Load Conversation State (runs concurrently with speculative search)
        var currentState = initialConversationState ?? await _stateStore.GetStateAsync(effectiveConvId) ?? ConversationState.CreateNew(effectiveConvId);
        var stateBefore = currentState;
        timings["StateLoad"] = stageStopwatch.ElapsedMilliseconds;
        _logger?.LogInformation("[Orchestrator] Conversation state loaded in {DurationMs}ms (Turn: {TurnCount}).", timings["StateLoad"], currentState.TurnCount);

        // 2. Run Conversational Query Refiner
        stageStopwatch.Restart();
        var refinement = await _queryRefiner.RefineQueryAsync(question, currentState);
        var effectiveQuestion = string.IsNullOrWhiteSpace(refinement.EffectiveQuestion) ? question : refinement.EffectiveQuestion;
        timings["QueryRefinement"] = stageStopwatch.ElapsedMilliseconds;
        _logger?.LogInformation("[Orchestrator] Query refinement completed in {DurationMs}ms. Effective question: \"{EffectiveQuestion}\".", timings["QueryRefinement"], effectiveQuestion);

        var refinementTrace = new QueryRefinementTrace(
            Relationship: refinement.RelationshipToPreviousTurn,
            ResolvedQuestion: refinement.ResolvedQuestion,
            EffectiveQuestion: effectiveQuestion,
            ConstraintsAdded: refinement.ConstraintsAdded,
            ConstraintsRemoved: refinement.ConstraintsRemoved,
            ConstraintsReplaced: refinement.ConstraintsReplaced,
            ReferencesResolved: refinement.ReferencesResolved
        );

        // 3. Handle Clarification if required by Query Refiner
        if (refinement.ClarificationRequired)
        {
            stageStopwatch.Restart();
            var clarificationGovResult = new InputGovernorResult(
                Intent: "CLARIFICATION",
                Confidence: 1.0,
                Entities: refinement.ActiveEntities.Select(e => new EntityInfo(e.Type, e.Name)).ToList(),
                RequestedAttributes: new List<string>(),
                Constraints: new List<string>(),
                ClarificationRequired: true,
                ClarificationReason: refinement.ClarificationReason ?? "Spørgsmålet er tvetydigt og kræver præcisering."
            );

            var clarificationExecutor = _executors[WorkflowType.Clarification];
            var (clarificationDraft, _, _) = await clarificationExecutor.ExecuteAsync(effectiveQuestion, clarificationGovResult, vectorStore);
            timings["ClarificationExecution"] = stageStopwatch.ElapsedMilliseconds;

            totalStopwatch.Stop();
            timings["Total"] = totalStopwatch.ElapsedMilliseconds;

            LogTimingSummary(question, effectiveQuestion, "Clarification", effectiveConvId, timings, totalStopwatch.ElapsedMilliseconds, promptTraces);

            var clarificationTrace = new ExecutionTrace(
                Question: effectiveQuestion,
                InputGovernor: clarificationGovResult,
                Workflow: WorkflowType.Clarification.ToString(),
                Retrievals: new List<RetrievalTrace>(),
                Evidence: new List<EvidenceClaim>(),
                DraftAnswer: clarificationDraft,
                OutputGovernor: new OutputGovernorResult(Approved: true, Issues: new List<OutputGovernorIssue>(), Action: "APPROVE"),
                FinalAnswer: clarificationDraft,
                OriginalQuestion: question,
                ConversationStateBefore: stateBefore,
                QueryRefinement: refinementTrace,
                ConversationStateAfter: currentState,
                Timings: timings,
                TotalDurationMs: totalStopwatch.ElapsedMilliseconds,
                PromptTraces: promptTraces
            );

            return (clarificationDraft, new List<DocumentChunk>(), clarificationTrace);
        }

        bool hasPreviousConstraints = currentState.ActiveConstraints != null && currentState.ActiveConstraints.Count > 0;
        bool hasRefinedConstraints = refinement.ActiveConstraints != null && refinement.ActiveConstraints.Count > 0;
        bool hasContextDependencies = (refinement.CandidateSet != null && refinement.CandidateSet.Count > 0) ||
                                       (currentState.CandidateSet != null && currentState.CandidateSet.Members.Count > 0);

        bool isCompatibilityOrReplacement = effectiveQuestion.Contains("erstat", StringComparison.OrdinalIgnoreCase) ||
                                            effectiveQuestion.Contains("replace", StringComparison.OrdinalIgnoreCase) ||
                                            effectiveQuestion.Contains("udskift", StringComparison.OrdinalIgnoreCase);

        bool canUseCache = !isCompatibilityOrReplacement &&
                           !hasPreviousConstraints &&
                           !hasRefinedConstraints &&
                           !hasContextDependencies &&
                           !refinement.ClarificationRequired;
        var cacheKey = effectiveQuestion.Trim().ToLowerInvariant();

        if (canUseCache && _queryResponseCache.TryGetValue(cacheKey, out var cachedEntry) && (DateTime.UtcNow - cachedEntry.CachedAt) < CacheTtl)
        {
            _logger?.LogInformation("[Orchestrator] Instant query cache hit for: \"{EffectiveQuestion}\"", effectiveQuestion);
            var cachedStateAfter = UpdateConversationState(currentState, refinement, cachedEntry.Trace.InputGovernor, cachedEntry.Trace.Evidence, effectiveQuestion);
            await _stateStore.SaveStateAsync(effectiveConvId, cachedStateAfter);

            var updatedTrace = new ExecutionTrace(
                Question: effectiveQuestion,
                InputGovernor: cachedEntry.Trace.InputGovernor,
                Workflow: cachedEntry.Trace.Workflow,
                Retrievals: cachedEntry.Trace.Retrievals,
                Evidence: cachedEntry.Trace.Evidence,
                DraftAnswer: cachedEntry.Trace.DraftAnswer,
                OutputGovernor: cachedEntry.Trace.OutputGovernor,
                FinalAnswer: cachedEntry.Answer,
                OriginalQuestion: question,
                ConversationStateBefore: stateBefore,
                QueryRefinement: refinementTrace,
                ConversationStateAfter: cachedStateAfter,
                Timings: new Dictionary<string, long> { ["CacheHit"] = totalStopwatch.ElapsedMilliseconds },
                TotalDurationMs: totalStopwatch.ElapsedMilliseconds,
                PromptTraces: new List<PromptTrace>()
            );
            return (cachedEntry.Answer, cachedEntry.Chunks, updatedTrace);
        }

        var conversationContext = new ConversationContext(
            ActiveEntities: refinement.ActiveEntities,
            ActiveConstraints: refinement.ActiveConstraints,
            CandidateSet: refinement.CandidateSet ?? currentState.CandidateSet?.Members,
            ReusableFacts: currentState.ValidatedFacts
        );

        var retrievals = new List<RetrievalTrace>();

        // 4. Start Input Governor and Initial Vector Search in Parallel
        stageStopwatch.Restart();
        var immediateProducts = _ebmParser.ExtractProductsFromText(effectiveQuestion);
        var productCodes = immediateProducts.Select(p => p.CleanCode).Distinct().ToList();

        Task<IEnumerable<DocumentChunk>> initialSearchTask;
        if (speculativeSearchTask != null &&
            (string.Equals(effectiveQuestion.Trim(), question.Trim(), StringComparison.OrdinalIgnoreCase) ||
             (rawProductCodes.Count > 0 && rawProductCodes.SequenceEqual(productCodes))))
        {
            initialSearchTask = speculativeSearchTask;
        }
        else if ((productCodes.Count > 0 && _documentRepository != null) || _ftsStore != null)
        {
            initialSearchTask = PerformHybridSearchAsync(effectiveQuestion, productCodes, vectorStore, _documentRepository);
        }
        else
        {
            initialSearchTask = vectorStore.SearchAsync(effectiveQuestion);
        }

        Task<InputGovernorResult> govResultTask;
        if (!string.IsNullOrWhiteSpace(refinement.InferredIntent))
        {
            var immediateEntities = immediateProducts.Select(p => new EntityInfo(
                p.FanFamily == FanFamilyType.Axial ? "axial_fan" : (p.FanFamily == FanFamilyType.Centrifugal ? "centrifugal_fan" : "fan"),
                p.RawCode)).ToList();

            var refinedEntities = refinement.ActiveEntities?.Select(e => new EntityInfo(e.Type, e.Name)).ToList() ?? new List<EntityInfo>();
            foreach (var ent in immediateEntities)
            {
                if (!refinedEntities.Any(e => string.Equals(e.Name, ent.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    refinedEntities.Add(ent);
                }
            }

            govResultTask = Task.FromResult(new InputGovernorResult(
                Intent: refinement.InferredIntent.Trim().ToUpperInvariant(),
                Confidence: 0.95,
                Entities: refinedEntities,
                RequestedAttributes: new List<string>(),
                Constraints: refinement.ActiveConstraints?.Select(c => $"{c.Attribute} {c.Operator} {c.Value} {c.Unit}".Trim()).ToList() ?? new List<string>(),
                ClarificationRequired: refinement.ClarificationRequired,
                ClarificationReason: refinement.ClarificationReason,
                ParsedEbmProducts: immediateProducts
            ));
        }
        else
        {
            govResultTask = _inputGovernor.GovernInputAsync(effectiveQuestion, question, conversationContext);
        }

        var govResult = await govResultTask;
        timings["InputGovernor"] = stageStopwatch.ElapsedMilliseconds;
        _logger?.LogInformation("[Orchestrator] Input governor completed in {DurationMs}ms (Intent: {Intent}, Confidence: {Confidence}).", timings["InputGovernor"], govResult.Intent, govResult.Confidence);

        // 5. Workflow Router
        var workflowType = _workflowRouter.RouteWorkflow(govResult);
        var executor = _executors[workflowType];

        // 6. Execute Initial Workflow / First Retrieval (reusing parallelized initial search)
        stageStopwatch.Restart();
        var (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(effectiveQuestion, govResult, vectorStore, initialSearchTask);

        // Positional Expansion: Expand context with adjacent neighbor chunks
        var expandedContextChunks = await _contextExpander.ExpandContextAsync(contextChunks, vectorStore);

        timings["WorkflowExecution"] = stageStopwatch.ElapsedMilliseconds;
        _logger?.LogInformation("[Orchestrator] Workflow execution ({Workflow}) completed in {DurationMs}ms (Initial Chunks: {InitialCount}, Expanded Chunks: {ChunkCount}).",
            workflowType, timings["WorkflowExecution"], contextChunks.Count, expandedContextChunks.Count);

        retrievals.Add(new RetrievalTrace(
            Purpose: $"Initial retrieval for workflow: {workflowType}",
            Query: effectiveQuestion,
            Results: expandedContextChunks.Select(c => c.Text).ToList()
        ));

        var allChunks = new List<DocumentChunk>(expandedContextChunks);
        var currentDraft = draftResponse;
        List<EvidenceClaim> evidenceClaims = new();

        // 7. Iterative Retrieval & Evidence Evaluation Loop
        stageStopwatch.Restart();
        int iterations = 0;
        bool isDomainWorkflow = (workflowType == WorkflowType.Overview || workflowType == WorkflowType.Compatibility || workflowType == WorkflowType.Comparison || workflowType == WorkflowType.Greeting);

        if (isDomainWorkflow)
        {
            _logger?.LogInformation("[Orchestrator] Bypassing LLM evidence evaluation for deterministic domain workflow: {WorkflowType}.", workflowType);
            evidenceClaims = ExtractDomainEvidenceClaims(workflowData, govResult);
            timings["EvidenceEvaluation"] = stageStopwatch.ElapsedMilliseconds;
            timings["EvidenceAndIterativeRetrievalTotal"] = stageStopwatch.ElapsedMilliseconds;
        }
        else
        {
            while (iterations < MaxRetrievalIterations)
            {
                iterations++;
                var evalStopwatch = Stopwatch.StartNew();

                // Evaluate Evidence
                evidenceClaims = await _evidenceEvaluator.EvaluateEvidenceAsync(effectiveQuestion, currentDraft, allChunks);
                evalStopwatch.Stop();
                timings[$"EvidenceEval_Iter{iterations}"] = evalStopwatch.ElapsedMilliseconds;

                // Check for missing/conflicting claims
                var missingClaims = evidenceClaims.Where(c => c.Status == "MISSING" || c.Status == "CONFLICTING").ToList();
                if (missingClaims.Count == 0)
                {
                    break;
                }

                // Perform targeted retrieval for the first missing/conflicting claim
                var targetClaim = missingClaims[0];
                var targetedQueryPrompt = $"Given the effective question '{effectiveQuestion}' and the missing or conflicting technical claim '{targetClaim.Claim}', write a single, precise keyword query to search a vector store for relevant documentation to resolve or support this claim.";

                var tqStopwatch = Stopwatch.StartNew();
                _logger?.LogInformation("[Orchestrator] Executing targeted retrieval query prompt for missing claim: \"{Claim}\".\nPrompt:\n{Prompt}", targetClaim.Claim, targetedQueryPrompt);
                var tqResult = await _llmClient.GenerateTextAsync(LlmRequest.FromPrompt(targetedQueryPrompt, requireJson: false));
                var targetedQuery = tqResult.Content;
                tqStopwatch.Stop();
                promptTraces.Add(new PromptTrace("IterativeRetrieval", $"TargetedQuery_Iter{iterations}", targetedQueryPrompt, targetedQuery, tqStopwatch.ElapsedMilliseconds, tqResult.Metadata.Model, tqResult.Metadata));

                var searchStopwatch = Stopwatch.StartNew();
                var additionalChunks = await vectorStore.SearchAsync(targetedQuery);
                searchStopwatch.Stop();
                timings[$"VectorSearch_Iter{iterations}"] = searchStopwatch.ElapsedMilliseconds;

                if (additionalChunks == null || !additionalChunks.Any())
                {
                    // No more evidence can be found
                    break;
                }

                // Positional Expansion on additional chunks
                var expandedAdditional = await _contextExpander.ExpandContextAsync(additionalChunks, vectorStore);

                // Merge additional chunks
                var initialCount = allChunks.Count;
                allChunks.AddRange(expandedAdditional);
                allChunks = allChunks.GroupBy(c => c.Id).Select(g => g.First()).OrderBy(c => c.DocumentId).ThenBy(c => c.Index).ToList();

                retrievals.Add(new RetrievalTrace(
                    Purpose: $"Iterative retrieval #{iterations} for claim: {targetClaim.Claim}",
                    Query: targetedQuery,
                    Results: expandedAdditional.Select(c => c.Text).ToList()
                ));

                if (allChunks.Count == initialCount)
                {
                    // No new chunks added
                    break;
                }

                // Re-run draft response generation with updated/larger context chunks for non-domain workflows
                if (workflowType == WorkflowType.SimpleRag || workflowType == WorkflowType.Diagnostic || workflowType == WorkflowType.Design)
                {
                    var redraftStopwatch = Stopwatch.StartNew();
                    currentDraft = await _llmService.GenerateResponseAsync(effectiveQuestion, allChunks);
                    redraftStopwatch.Stop();
                    timings[$"Redraft_Iter{iterations}"] = redraftStopwatch.ElapsedMilliseconds;
                    promptTraces.Add(new PromptTrace("IterativeRetrieval", $"Redraft_Iter{iterations}", $"Query: {effectiveQuestion}, Chunks: {allChunks.Count}", currentDraft, redraftStopwatch.ElapsedMilliseconds));
                }
            }
            timings["EvidenceAndIterativeRetrievalTotal"] = stageStopwatch.ElapsedMilliseconds;
            _logger?.LogInformation("[Orchestrator] Evidence evaluation and iterative retrieval completed in {DurationMs}ms ({IterationCount} iterations).", timings["EvidenceAndIterativeRetrievalTotal"], iterations);
        }

        // 8. Answer Composer (Trim context to top 8 most relevant chunks to optimize prefill latency)
        stageStopwatch.Restart();
        var targetCodes = GetTargetProductCodesForComposer(productCodes, workflowData);
        var chunksForComposer = SelectChunksForComposerAndCitations(allChunks, targetCodes);
        string composedAnswer = (workflowType == WorkflowType.Overview || workflowType == WorkflowType.Greeting)
            ? currentDraft
            : await _answerComposer.ComposeAnswerAsync(effectiveQuestion, govResult, evidenceClaims, chunksForComposer, currentDraft, workflowData);
        timings["AnswerComposition"] = stageStopwatch.ElapsedMilliseconds;
        _logger?.LogInformation("[Orchestrator] Answer composition completed in {DurationMs}ms (Length: {Length} chars).", timings["AnswerComposition"], composedAnswer.Length);

        // 9. Output Governor Validation & Bounded Regeneration Loop
        stageStopwatch.Restart();
        int regenAttempts = 0;
        OutputGovernorResult? govOutputResult = null;
        string finalAnswer = composedAnswer;

        if (workflowType == WorkflowType.Greeting || workflowType == WorkflowType.Overview || workflowType == WorkflowType.Compatibility || workflowType == WorkflowType.Comparison || workflowType == WorkflowType.Calculation)
        {
            govOutputResult = new OutputGovernorResult(Approved: true, Issues: new List<OutputGovernorIssue>(), Action: "APPROVE");
        }
        else
        {
            while (regenAttempts < MaxRegenerationAttempts)
            {
                var govTimer = Stopwatch.StartNew();
                govOutputResult = await _outputGovernor.ValidateOutputAsync(effectiveQuestion, finalAnswer, allChunks);
                govTimer.Stop();
                timings[$"OutputGovernorValidation_Attempt{regenAttempts + 1}"] = govTimer.ElapsedMilliseconds;

                var isInfrastructureFailure = !govOutputResult.Approved &&
                    (govOutputResult.Issues?.All(i => i.Type == "EMPTY_VALIDATION_RESULT" || i.Type == "VALIDATION_PROVIDER_ERROR") ?? false);

                if (govOutputResult.Approved || govOutputResult.Action == "APPROVE" || isInfrastructureFailure)
                {
                    if (isInfrastructureFailure)
                    {
                        _logger?.LogWarning(
                            "[Orchestrator] OutputGovernor validation provider encountered an infrastructure failure ({Error}). Preserving generated answer.",
                            string.Join("; ", govOutputResult.Issues?.Select(i => i.Claim) ?? Enumerable.Empty<string>()));
                    }
                    break;
                }

                if (govOutputResult.Action == "REQUEST_CLARIFICATION")
                {
                    var clarifyPrompt = $"The user asked: '{effectiveQuestion}'. Please formulate a polite response in the EXACT same language as the user's question (or in Danish if the language cannot be detected) asking them to clarify or provide additional details/model numbers.";
                    var clarifyTimer = Stopwatch.StartNew();
                    _logger?.LogInformation("[Orchestrator] Executing OutputGovernor clarification prompt.\nPrompt:\n{Prompt}", clarifyPrompt);
                    var clarifyRes = await _llmClient.GenerateTextAsync(LlmRequest.FromPrompt(clarifyPrompt, requireJson: false));
                    finalAnswer = clarifyRes.Content;
                    clarifyTimer.Stop();
                    promptTraces.Add(new PromptTrace("OutputGovernor", "RequestClarification", clarifyPrompt, finalAnswer, clarifyTimer.ElapsedMilliseconds, clarifyRes.Metadata.Model, clarifyRes.Metadata));
                    break;
                }

                regenAttempts++;

                if (regenAttempts >= MaxRegenerationAttempts && govOutputResult.Action == "FAIL_SAFE")
                {
                    var failSafePrompt = $"The user asked: '{effectiveQuestion}'. Please formulate a polite response in the EXACT same language as the user's question (or in Danish if the language cannot be detected) explaining that the available search results contain conflicting or insufficient data to provide a safe verified answer, and advise them to contact technical support.";
                    var failSafeTimer = Stopwatch.StartNew();
                    _logger?.LogInformation("[Orchestrator] Executing OutputGovernor fail-safe prompt.\nPrompt:\n{Prompt}", failSafePrompt);
                    var failSafeRes = await _llmClient.GenerateTextAsync(LlmRequest.FromPrompt(failSafePrompt, requireJson: false));
                    finalAnswer = failSafeRes.Content;
                    failSafeTimer.Stop();
                    promptTraces.Add(new PromptTrace("OutputGovernor", "FailSafe", failSafePrompt, finalAnswer, failSafeTimer.ElapsedMilliseconds, failSafeRes.Metadata.Model, failSafeRes.Metadata));
                    break;
                }

                // Otherwise, regenerate with Output Governor feedback
                var issues = govOutputResult.Issues ?? new List<OutputGovernorIssue>();
                var issuesList = issues.Count > 0
                    ? string.Join("\n", issues.Select(i => $"- [{i.Type}] {i.Claim} ({i.Severity})"))
                    : "Ensure the answer only makes claims strictly verified by the retrieved context chunks or ebm-papst domain rules.";

                var regenPrompt = $$"""
                    You are the Answer Composer. Your previous response was rejected by the Output Governor due to the following issues:
                    {{issuesList}}

                    Please rewrite the response, resolving all these issues. Ensure every claim is fully supported by the retrieved documentation or domain rules. If information is not found in the context, clearly explain that it is not specified rather than making assumptions.
                    CRITICAL LANGUAGE REQUIREMENT: You MUST write the ENTIRE response in the EXACT same language as the user's question. If the nature of the question does not allow the language to be detected (e.g. only product codes, numbers, or technical parameters), you MUST write in the application's language: Danish (Dansk).

                    Original Question: {{effectiveQuestion}}
                    Retrieved Context:
                    {{string.Join("\n\n", allChunks.Select(c => $"[Source: {c.FileName ?? c.DocumentId}] {c.Text}"))}}
                    """;

                var regenTimer = Stopwatch.StartNew();
                _logger?.LogInformation("[Orchestrator] Executing regeneration prompt (Attempt {Attempt}).\nPrompt:\n{Prompt}", regenAttempts, regenPrompt);
                var regenRes = await _llmClient.GenerateTextAsync(LlmRequest.FromPrompt(regenPrompt, requireJson: false));
                finalAnswer = regenRes.Content;
                regenTimer.Stop();
                timings[$"Regeneration_Attempt{regenAttempts}"] = regenTimer.ElapsedMilliseconds;
                promptTraces.Add(new PromptTrace("OutputGovernor", $"Regeneration_Attempt{regenAttempts}", regenPrompt, finalAnswer, regenTimer.ElapsedMilliseconds, regenRes.Metadata.Model, regenRes.Metadata));
            }

            // If the loop exited after regenerating, validate the final rewritten answer
            if (govOutputResult != null && !govOutputResult.Approved && govOutputResult.Action != "REQUEST_CLARIFICATION" && govOutputResult.Action != "FAIL_SAFE")
            {
                var finalGovTimer = Stopwatch.StartNew();
                govOutputResult = await _outputGovernor.ValidateOutputAsync(effectiveQuestion, finalAnswer, allChunks);
                finalGovTimer.Stop();
                timings["OutputGovernorValidation_Final"] = finalGovTimer.ElapsedMilliseconds;

                if (!govOutputResult.Approved)
                {
                    _logger?.LogWarning(
                        "[Orchestrator] OutputGovernor rejected answer after {RegenAttempts} regenerations. Returning controlled fail-safe.",
                        regenAttempts);

                    finalAnswer = "Der kunne ikke formuleres et verificeret svar ud fra den tilgængelige tekniske dokumentation. Kontakt venligst teknisk support for verificering af disse specifikationer.";
                    govOutputResult = new OutputGovernorResult(
                        Approved: false,
                        Issues: govOutputResult.Issues ?? new List<OutputGovernorIssue>
                        {
                            new OutputGovernorIssue("RETRY_LIMIT_EXCEEDED", "Svaret kunne ikke verificeres efter gentagne regenereringsforsøg.", "HIGH")
                        },
                        Action: "FAIL_SAFE"
                    );
                }
            }
        }
        timings["OutputGovernorTotal"] = stageStopwatch.ElapsedMilliseconds;
        _logger?.LogInformation("[Orchestrator] Output governor and validation loop completed in {DurationMs}ms (Action: {Action}, RegenAttempts: {RegenAttempts}).", timings["OutputGovernorTotal"], govOutputResult?.Action, regenAttempts);

        // 10. Update Conversation State (Committed upon approval)
        stageStopwatch.Restart();
        var stateAfter = UpdateConversationState(currentState, refinement, govResult, evidenceClaims, effectiveQuestion);
        await _stateStore.SaveStateAsync(effectiveConvId, stateAfter);
        timings["StateSave"] = stageStopwatch.ElapsedMilliseconds;

        totalStopwatch.Stop();
        timings["Total"] = totalStopwatch.ElapsedMilliseconds;

        LogTimingSummary(question, effectiveQuestion, workflowType.ToString(), effectiveConvId, timings, totalStopwatch.ElapsedMilliseconds, promptTraces);

        var trace = new ExecutionTrace(
            Question: effectiveQuestion,
            InputGovernor: govResult,
            Workflow: workflowType.ToString(),
            Retrievals: retrievals,
            Evidence: evidenceClaims,
            DraftAnswer: currentDraft,
            OutputGovernor: govOutputResult,
            FinalAnswer: finalAnswer,
            OriginalQuestion: question,
            ConversationStateBefore: stateBefore,
            QueryRefinement: refinementTrace,
            ConversationStateAfter: stateAfter,
            Timings: timings,
            TotalDurationMs: totalStopwatch.ElapsedMilliseconds,
            PromptTraces: promptTraces
        );

        if (canUseCache && workflowType != WorkflowType.Clarification && (govOutputResult?.Approved ?? false) && !string.IsNullOrWhiteSpace(finalAnswer))
        {
            CacheQueryResult(cacheKey, finalAnswer, chunksForComposer, trace, queryGeneration);
        }

        return (finalAnswer, chunksForComposer, trace);
    }

    public async IAsyncEnumerable<OrchestrationStreamEvent> ProcessQueryStreamAsync(
        string question,
        IVectorStore vectorStore,
        string? conversationId,
        ConversationState? initialConversationState = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(question))
            throw new ArgumentNullException(nameof(question));

        var totalStopwatch = Stopwatch.StartNew();
        var stageStopwatch = Stopwatch.StartNew();
        var timings = new Dictionary<string, long>();
        var promptTraces = new List<PromptTrace>();
        var queryGeneration = Interlocked.Read(ref _cacheGeneration);

        var effectiveConvId = conversationId ?? initialConversationState?.ConversationId ?? Guid.NewGuid().ToString();
        _logger?.LogInformation("Starting streaming RAG query processing for question: \"{Question}\" (ConversationId: {ConversationId})", question, effectiveConvId);

        // 0. Speculatively initiate initial hybrid/vector search in parallel with conversation state loading and query refinement
        var rawImmediateProducts = _ebmParser.ExtractProductsFromText(question);
        var rawProductCodes = rawImmediateProducts.Select(p => p.CleanCode).Distinct().ToList();

        Task<IEnumerable<DocumentChunk>>? speculativeSearchTask = null;
        if ((rawProductCodes.Count > 0 && _documentRepository != null) || _ftsStore != null)
        {
            speculativeSearchTask = PerformHybridSearchAsync(question, rawProductCodes, vectorStore, _documentRepository);
        }
        else
        {
            speculativeSearchTask = vectorStore.SearchAsync(question);
        }

        // 1. Load Conversation State
        var currentState = initialConversationState ?? await _stateStore.GetStateAsync(effectiveConvId) ?? ConversationState.CreateNew(effectiveConvId);
        var stateBefore = currentState;
        timings["StateLoad"] = stageStopwatch.ElapsedMilliseconds;

        // 2. Run Conversational Query Refiner
        stageStopwatch.Restart();
        var refinement = await _queryRefiner.RefineQueryAsync(question, currentState);
        var effectiveQuestion = string.IsNullOrWhiteSpace(refinement.EffectiveQuestion) ? question : refinement.EffectiveQuestion;
        timings["QueryRefinement"] = stageStopwatch.ElapsedMilliseconds;

        var refinementTrace = new QueryRefinementTrace(
            Relationship: refinement.RelationshipToPreviousTurn,
            ResolvedQuestion: refinement.ResolvedQuestion,
            EffectiveQuestion: effectiveQuestion,
            ConstraintsAdded: refinement.ConstraintsAdded,
            ConstraintsRemoved: refinement.ConstraintsRemoved,
            ConstraintsReplaced: refinement.ConstraintsReplaced,
            ReferencesResolved: refinement.ReferencesResolved
        );

        // 3. Handle Clarification if required by Query Refiner
        if (refinement.ClarificationRequired)
        {
            stageStopwatch.Restart();
            var clarificationGovResult = new InputGovernorResult(
                Intent: "CLARIFICATION",
                Confidence: 1.0,
                Entities: refinement.ActiveEntities.Select(e => new EntityInfo(e.Type, e.Name)).ToList(),
                RequestedAttributes: new List<string>(),
                Constraints: new List<string>(),
                ClarificationRequired: true,
                ClarificationReason: refinement.ClarificationReason ?? "Spørgsmålet er tvetydigt og kræver præcisering."
            );

            var clarificationExecutor = _executors[WorkflowType.Clarification];
            var (clarificationDraft, _, _) = await clarificationExecutor.ExecuteAsync(effectiveQuestion, clarificationGovResult, vectorStore);
            timings["ClarificationExecution"] = stageStopwatch.ElapsedMilliseconds;

            totalStopwatch.Stop();
            timings["Total"] = totalStopwatch.ElapsedMilliseconds;

            LogTimingSummary(question, effectiveQuestion, "Clarification", effectiveConvId, timings, totalStopwatch.ElapsedMilliseconds, promptTraces);

            var clarificationTrace = new ExecutionTrace(
                Question: effectiveQuestion,
                InputGovernor: clarificationGovResult,
                Workflow: WorkflowType.Clarification.ToString(),
                Retrievals: new List<RetrievalTrace>(),
                Evidence: new List<EvidenceClaim>(),
                DraftAnswer: clarificationDraft,
                OutputGovernor: new OutputGovernorResult(Approved: true, Issues: new List<OutputGovernorIssue>(), Action: "APPROVE"),
                FinalAnswer: clarificationDraft,
                OriginalQuestion: question,
                ConversationStateBefore: stateBefore,
                QueryRefinement: refinementTrace,
                ConversationStateAfter: currentState,
                Timings: timings,
                TotalDurationMs: totalStopwatch.ElapsedMilliseconds,
                PromptTraces: promptTraces
            );

            yield return new OrchestrationStreamEvent("citations", null, new List<DocumentChunk>(), effectiveConvId);
            yield return new OrchestrationStreamEvent("chunk", clarificationDraft);
            yield return new OrchestrationStreamEvent("done", null, new List<DocumentChunk>(), effectiveConvId, clarificationTrace);
            yield break;
        }

        bool hasPreviousConstraints = currentState.ActiveConstraints != null && currentState.ActiveConstraints.Count > 0;
        bool hasRefinedConstraints = refinement.ActiveConstraints != null && refinement.ActiveConstraints.Count > 0;
        bool hasContextDependencies = (refinement.CandidateSet != null && refinement.CandidateSet.Count > 0) ||
                                       (currentState.CandidateSet != null && currentState.CandidateSet.Members.Count > 0);

        bool isCompatibilityOrReplacement = effectiveQuestion.Contains("erstat", StringComparison.OrdinalIgnoreCase) ||
                                            effectiveQuestion.Contains("replace", StringComparison.OrdinalIgnoreCase) ||
                                            effectiveQuestion.Contains("udskift", StringComparison.OrdinalIgnoreCase);

        bool canUseCache = !isCompatibilityOrReplacement &&
                           !hasPreviousConstraints &&
                           !hasRefinedConstraints &&
                           !hasContextDependencies &&
                           !refinement.ClarificationRequired;
        var cacheKey = effectiveQuestion.Trim().ToLowerInvariant();

        if (canUseCache && _queryResponseCache.TryGetValue(cacheKey, out var cachedEntry) && (DateTime.UtcNow - cachedEntry.CachedAt) < CacheTtl)
        {
            _logger?.LogInformation("[Orchestrator] Instant query cache hit for streaming: \"{EffectiveQuestion}\"", effectiveQuestion);
            var cachedStateAfter = UpdateConversationState(currentState, refinement, cachedEntry.Trace.InputGovernor, cachedEntry.Trace.Evidence, effectiveQuestion);
            await _stateStore.SaveStateAsync(effectiveConvId, cachedStateAfter);

            var updatedTrace = new ExecutionTrace(
                Question: effectiveQuestion,
                InputGovernor: cachedEntry.Trace.InputGovernor,
                Workflow: cachedEntry.Trace.Workflow,
                Retrievals: cachedEntry.Trace.Retrievals,
                Evidence: cachedEntry.Trace.Evidence,
                DraftAnswer: cachedEntry.Trace.DraftAnswer,
                OutputGovernor: cachedEntry.Trace.OutputGovernor,
                FinalAnswer: cachedEntry.Answer,
                OriginalQuestion: question,
                ConversationStateBefore: stateBefore,
                QueryRefinement: refinementTrace,
                ConversationStateAfter: cachedStateAfter,
                Timings: new Dictionary<string, long> { ["CacheHit"] = totalStopwatch.ElapsedMilliseconds },
                TotalDurationMs: totalStopwatch.ElapsedMilliseconds,
                PromptTraces: new List<PromptTrace>()
            );

            yield return new OrchestrationStreamEvent("citations", null, cachedEntry.Chunks, effectiveConvId);
            yield return new OrchestrationStreamEvent("chunk", cachedEntry.Answer);
            yield return new OrchestrationStreamEvent("done", null, cachedEntry.Chunks, effectiveConvId, updatedTrace);
            yield break;
        }

        var conversationContext = new ConversationContext(
            ActiveEntities: refinement.ActiveEntities,
            ActiveConstraints: refinement.ActiveConstraints,
            CandidateSet: refinement.CandidateSet ?? currentState.CandidateSet?.Members,
            ReusableFacts: currentState.ValidatedFacts
        );

        var retrievals = new List<RetrievalTrace>();

        // 4. Start Input Governor and Initial Vector Search in Parallel
        stageStopwatch.Restart();
        var immediateProducts = _ebmParser.ExtractProductsFromText(effectiveQuestion);
        var productCodes = immediateProducts.Select(p => p.CleanCode).Distinct().ToList();

        Task<IEnumerable<DocumentChunk>> initialSearchTask;
        if (speculativeSearchTask != null &&
            (string.Equals(effectiveQuestion.Trim(), question.Trim(), StringComparison.OrdinalIgnoreCase) ||
             (rawProductCodes.Count > 0 && rawProductCodes.SequenceEqual(productCodes))))
        {
            initialSearchTask = speculativeSearchTask;
        }
        else if ((productCodes.Count > 0 && _documentRepository != null) || _ftsStore != null)
        {
            initialSearchTask = PerformHybridSearchAsync(effectiveQuestion, productCodes, vectorStore, _documentRepository);
        }
        else
        {
            initialSearchTask = vectorStore.SearchAsync(effectiveQuestion);
        }

        Task<InputGovernorResult> govResultTask;
        if (!string.IsNullOrWhiteSpace(refinement.InferredIntent))
        {
            var immediateEntities = immediateProducts.Select(p => new EntityInfo(
                p.FanFamily == FanFamilyType.Axial ? "axial_fan" : (p.FanFamily == FanFamilyType.Centrifugal ? "centrifugal_fan" : "fan"),
                p.RawCode)).ToList();

            var refinedEntities = refinement.ActiveEntities?.Select(e => new EntityInfo(e.Type, e.Name)).ToList() ?? new List<EntityInfo>();
            foreach (var ent in immediateEntities)
            {
                if (!refinedEntities.Any(e => string.Equals(e.Name, ent.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    refinedEntities.Add(ent);
                }
            }

            govResultTask = Task.FromResult(new InputGovernorResult(
                Intent: refinement.InferredIntent.Trim().ToUpperInvariant(),
                Confidence: 0.95,
                Entities: refinedEntities,
                RequestedAttributes: new List<string>(),
                Constraints: refinement.ActiveConstraints?.Select(c => $"{c.Attribute} {c.Operator} {c.Value} {c.Unit}".Trim()).ToList() ?? new List<string>(),
                ClarificationRequired: refinement.ClarificationRequired,
                ClarificationReason: refinement.ClarificationReason,
                ParsedEbmProducts: immediateProducts
            ));
        }
        else
        {
            govResultTask = _inputGovernor.GovernInputAsync(effectiveQuestion, question, conversationContext);
        }

        var govResult = await govResultTask;
        timings["InputGovernor"] = stageStopwatch.ElapsedMilliseconds;

        // 5. Workflow Router
        var workflowType = _workflowRouter.RouteWorkflow(govResult);
        var executor = _executors[workflowType];

        // 6. Execute Initial Workflow (Fast-path: SimpleRag bypasses redundant intermediate draft generation)
        stageStopwatch.Restart();
        string draftResponse = string.Empty;
        List<DocumentChunk> contextChunks;
        object? workflowData = null;

        if (workflowType == WorkflowType.SimpleRag)
        {
            contextChunks = (initialSearchTask != null ? (await initialSearchTask).ToList() : (await vectorStore.SearchAsync(effectiveQuestion)).ToList());
        }
        else
        {
            (draftResponse, contextChunks, workflowData) = await executor.ExecuteAsync(effectiveQuestion, govResult, vectorStore, initialSearchTask, isStreaming: true);
        }

        // Positional Expansion: Expand context with adjacent neighbor chunks
        var expandedContextChunks = await _contextExpander.ExpandContextAsync(contextChunks, vectorStore, cancellationToken: cancellationToken);

        timings["WorkflowExecution"] = stageStopwatch.ElapsedMilliseconds;

        retrievals.Add(new RetrievalTrace(
            Purpose: $"Initial retrieval for workflow: {workflowType}",
            Query: effectiveQuestion,
            Results: expandedContextChunks.Select(c => c.Text).ToList()
        ));

        var allChunks = new List<DocumentChunk>(expandedContextChunks);

        // 7. Evidence evaluation
        stageStopwatch.Restart();
        bool isDomainWorkflow = (workflowType == WorkflowType.Overview || workflowType == WorkflowType.Compatibility || workflowType == WorkflowType.Comparison || workflowType == WorkflowType.Greeting || workflowType == WorkflowType.SimpleRag);
        List<EvidenceClaim> evidenceClaims;

        if (isDomainWorkflow)
        {
            _logger?.LogInformation("[Orchestrator] Bypassing LLM evidence evaluation for streamlined workflow: {WorkflowType}.", workflowType);
            evidenceClaims = ExtractDomainEvidenceClaims(workflowData, govResult);
            timings["EvidenceEvaluation"] = stageStopwatch.ElapsedMilliseconds;
        }
        else
        {
            evidenceClaims = await _evidenceEvaluator.EvaluateEvidenceAsync(effectiveQuestion, draftResponse, allChunks);
            timings["EvidenceEvaluation"] = stageStopwatch.ElapsedMilliseconds;
        }

        // 8. Stream the Answer in Real-Time (Trim context to top 8 most relevant chunks to optimize TTFT prefill latency)
        var targetCodes = GetTargetProductCodesForComposer(productCodes, workflowData);
        var chunksForComposer = SelectChunksForComposerAndCitations(allChunks, targetCodes);

        // Yield citations event as soon as retrieved chunks are ready
        yield return new OrchestrationStreamEvent("citations", null, chunksForComposer, effectiveConvId);

        stageStopwatch.Restart();
        var streamTtftStopwatch = Stopwatch.StartNew();
        bool firstChunk = false;
        var answerSb = new StringBuilder();

        if (workflowType == WorkflowType.Overview || workflowType == WorkflowType.Greeting)
        {
            answerSb.Append(draftResponse);
            yield return new OrchestrationStreamEvent("chunk", draftResponse);
        }
        else
        {
            await foreach (var chunk in _answerComposer.StreamAnswerAsync(effectiveQuestion, govResult, evidenceClaims, chunksForComposer, draftResponse, workflowData, cancellationToken))
            {
                if (!firstChunk)
                {
                    firstChunk = true;
                    timings["TimeToFirstToken"] = streamTtftStopwatch.ElapsedMilliseconds;
                    _logger?.LogInformation("[Orchestrator] First streamed token yielded in {DurationMs}ms.", timings["TimeToFirstToken"]);
                }
                answerSb.Append(chunk);
                yield return new OrchestrationStreamEvent("chunk", chunk);
            }
        }
        timings["AnswerStreamDuration"] = stageStopwatch.ElapsedMilliseconds;

        var finalAnswer = answerSb.ToString();

        // 8. Output Governor Validation
        stageStopwatch.Restart();
        OutputGovernorResult govOutputResult;
        if (workflowType == WorkflowType.Overview || workflowType == WorkflowType.Greeting || workflowType == WorkflowType.Compatibility || workflowType == WorkflowType.Comparison || workflowType == WorkflowType.Calculation || string.IsNullOrWhiteSpace(finalAnswer))
        {
            govOutputResult = new OutputGovernorResult(Approved: true, Issues: new List<OutputGovernorIssue>(), Action: "APPROVE");
        }
        else
        {
            govOutputResult = await _outputGovernor.ValidateOutputAsync(effectiveQuestion, finalAnswer, chunksForComposer);
            var isInfrastructureFailure = !govOutputResult.Approved &&
                (govOutputResult.Issues?.All(i => i.Type == "EMPTY_VALIDATION_RESULT" || i.Type == "VALIDATION_PROVIDER_ERROR") ?? false);

            if (!govOutputResult.Approved && !isInfrastructureFailure)
            {
                _logger?.LogWarning(
                    "[Orchestrator] Streamed answer for '{Question}' flagged by OutputGovernor (Action: {Action}, Issues: {Count}). Emitting replacement event.",
                    effectiveQuestion, govOutputResult.Action, govOutputResult.Issues?.Count ?? 0);

                var issuesList = govOutputResult.Issues != null && govOutputResult.Issues.Count > 0
                    ? string.Join("; ", govOutputResult.Issues.Select(i => i.Claim))
                    : "Uunderstøttede tekniske påstande identificeret.";

                var safeReplacement = $"*Svaret kunne ikke verificeres mod den tekniske dokumentation og blev tilbageholdt af kvalitetskontrollen ({issuesList}). Kontakt venligst teknisk support.*";

                finalAnswer = safeReplacement;
                yield return new OrchestrationStreamEvent("replace", safeReplacement, chunksForComposer, effectiveConvId);
            }
            else if (isInfrastructureFailure)
            {
                _logger?.LogWarning(
                    "[Orchestrator] OutputGovernor validation provider encountered an infrastructure failure ({Error}). Preserving streamed answer.",
                    string.Join("; ", govOutputResult.Issues?.Select(i => i.Claim) ?? Enumerable.Empty<string>()));
            }
        }
        timings["OutputGovernorValidation"] = stageStopwatch.ElapsedMilliseconds;

        // 9. Update Conversation State
        stageStopwatch.Restart();
        var stateAfter = UpdateConversationState(currentState, refinement, govResult, evidenceClaims, effectiveQuestion);
        await _stateStore.SaveStateAsync(effectiveConvId, stateAfter);
        timings["StateSave"] = stageStopwatch.ElapsedMilliseconds;

        totalStopwatch.Stop();
        timings["Total"] = totalStopwatch.ElapsedMilliseconds;

        LogTimingSummary(question, effectiveQuestion, workflowType.ToString(), effectiveConvId, timings, totalStopwatch.ElapsedMilliseconds, promptTraces);

        var trace = new ExecutionTrace(
            Question: effectiveQuestion,
            InputGovernor: govResult,
            Workflow: workflowType.ToString(),
            Retrievals: retrievals,
            Evidence: evidenceClaims,
            DraftAnswer: draftResponse,
            OutputGovernor: govOutputResult,
            FinalAnswer: finalAnswer,
            OriginalQuestion: question,
            ConversationStateBefore: stateBefore,
            QueryRefinement: refinementTrace,
            ConversationStateAfter: stateAfter,
            Timings: timings,
            TotalDurationMs: totalStopwatch.ElapsedMilliseconds,
            PromptTraces: promptTraces
        );

        if (canUseCache && workflowType != WorkflowType.Clarification && govOutputResult.Approved && !string.IsNullOrWhiteSpace(finalAnswer))
        {
            CacheQueryResult(cacheKey, finalAnswer, chunksForComposer, trace, queryGeneration);
        }

        yield return new OrchestrationStreamEvent("done", null, chunksForComposer, effectiveConvId, trace);
    }

    private static void CacheQueryResult(string key, string answer, List<DocumentChunk> chunks, ExecutionTrace trace, long queryGeneration)
    {
        if (queryGeneration != Interlocked.Read(ref _cacheGeneration))
        {
            // Cache was invalidated while this query was in flight: discard stale answer!
            return;
        }

        if (_queryResponseCache.Count >= MaxCacheSize)
        {
            var oldKeys = _queryResponseCache
                .OrderBy(kv => kv.Value.CachedAt)
                .Take(500)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var k in oldKeys)
            {
                _queryResponseCache.TryRemove(k, out _);
            }
        }
        _queryResponseCache[key] = new QueryCacheEntry(answer, chunks, trace, DateTime.UtcNow);
    }

    private void LogTimingSummary(
        string question,
        string effectiveQuestion,
        string workflow,
        string conversationId,
        Dictionary<string, long> timings,
        long totalDurationMs,
        List<PromptTrace> promptTraces
    )
    {
        if (_logger == null) return;

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("==================== RAG PIPELINE TIMING BREAKDOWN ====================");
        sb.AppendLine($"Total Duration     : {totalDurationMs:N0} ms");
        sb.AppendLine($"Question           : \"{question}\"");
        if (!string.Equals(question, effectiveQuestion, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"Effective Question : \"{effectiveQuestion}\"");
        }
        sb.AppendLine($"Workflow           : {workflow}");
        sb.AppendLine($"Conversation ID    : {conversationId}");
        sb.AppendLine();
        sb.AppendLine("Stage Timings:");
        foreach (var kvp in timings)
        {
            double percentage = totalDurationMs > 0 ? (kvp.Value * 100.0 / totalDurationMs) : 0;
            sb.AppendLine($"  - {kvp.Key.PadRight(35)}: {kvp.Value,6:N0} ms ({percentage,5:F1}%)");
        }

        if (promptTraces != null && promptTraces.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Prompts Tracked ({promptTraces.Count}):");
            for (int i = 0; i < promptTraces.Count; i++)
            {
                var p = promptTraces[i];
                var preview = p.Prompt.Length <= 100
                    ? p.Prompt.Replace("\r", "").Replace("\n", " ")
                    : p.Prompt.Substring(0, 97).Replace("\r", "").Replace("\n", " ") + "...";
                sb.AppendLine($"  {i + 1}. [{p.Stage} / {p.PromptName}] {p.DurationMs:N0} ms ({p.Prompt.Length:N0} chars): \"{preview}\"");
            }
        }
        sb.AppendLine("=======================================================================");

        _logger.LogInformation("{TimingSummary}", sb.ToString());
        _logger.LogInformation(
            "RAG Pipeline finished in {TotalDurationMs}ms (Workflow: {Workflow}, ConversationId: {ConversationId}). Timings: {@Timings}",
            totalDurationMs, workflow, conversationId, timings);
    }

    private ConversationState UpdateConversationState(
        ConversationState currentState,
        QueryRefinementResult refinement,
        InputGovernorResult? govResult,
        List<EvidenceClaim>? evidenceClaims,
        string effectiveQuestion
    )
    {
        int newTurnCount = currentState.TurnCount + 1;
        var refinementEntities = refinement.ActiveEntities ?? new List<ConversationEntity>();
        var refinementConstraints = refinement.ActiveConstraints ?? new List<ConversationConstraint>();
        var currentEntities = currentState.ActiveEntities ?? new List<ConversationEntity>();
        var currentConstraints = currentState.ActiveConstraints ?? new List<ConversationConstraint>();
        var safeIntent = govResult?.Intent ?? "SPEC_LOOKUP";

        if (refinement.RelationshipToPreviousTurn == TurnRelationship.NewTopic || refinement.NewTopic)
        {
            var newEntities = refinementEntities.ToList();
            var newConstraints = refinementConstraints.ToList();
            var newCandidateSet = refinement.CandidateSet != null && refinement.CandidateSet.Count > 0
                ? new CandidateSet("entity", refinement.CandidateSet, newTurnCount)
                : null;

            return new ConversationState(
                ConversationId: currentState.ConversationId,
                Topic: newEntities.FirstOrDefault()?.Name ?? "general",
                ActiveEntities: newEntities,
                ActiveConstraints: newConstraints,
                CandidateSet: newCandidateSet,
                ValidatedFacts: ExtractValidatedFacts(evidenceClaims ?? new List<EvidenceClaim>(), newEntities, newTurnCount),
                DerivedFacts: ExtractDerivedFacts(evidenceClaims ?? new List<EvidenceClaim>(), newEntities, newTurnCount),
                UnresolvedReferences: new List<string>(),
                LastIntent: safeIntent,
                LastEffectiveQuestion: effectiveQuestion,
                TopicVersion: currentState.TopicVersion + 1,
                TurnCount: newTurnCount,
                OwnerUserId: currentState.OwnerUserId
            );
        }

        if (refinement.RelationshipToPreviousTurn == TurnRelationship.Reset)
        {
            var newEntities = refinementEntities.ToList();
            var newConstraints = refinementConstraints.ToList();

            return new ConversationState(
                ConversationId: currentState.ConversationId,
                Topic: currentState.Topic,
                ActiveEntities: newEntities,
                ActiveConstraints: newConstraints,
                CandidateSet: null,
                ValidatedFacts: new List<ConversationFact>(),
                DerivedFacts: new List<ConversationFact>(),
                UnresolvedReferences: new List<string>(),
                LastIntent: safeIntent,
                LastEffectiveQuestion: effectiveQuestion,
                TopicVersion: currentState.TopicVersion + 1,
                TurnCount: newTurnCount,
                OwnerUserId: currentState.OwnerUserId
            );
        }

        // CONTINUES / REFINES / MODIFIES
        // 1. Merge active entities
        var mergedEntities = new List<ConversationEntity>(currentEntities);
        foreach (var entity in refinementEntities)
        {
            if (!mergedEntities.Any(e => string.Equals(e.Name, entity.Name, StringComparison.OrdinalIgnoreCase)))
            {
                mergedEntities.Add(entity);
            }
        }

        // 2. Active constraints update (replacement, removal, addition)
        var updatedConstraints = new List<ConversationConstraint>(currentConstraints);

        // Remove constraints
        if (refinement.ConstraintsRemoved != null)
        {
            foreach (var removed in refinement.ConstraintsRemoved)
            {
                if (removed == null) continue;
                updatedConstraints.RemoveAll(c => string.Equals(c.Attribute, removed.Attribute, StringComparison.OrdinalIgnoreCase) ||
                                                  string.Equals(c.Value, removed.Value, StringComparison.OrdinalIgnoreCase));
            }
        }

        // Replace constraints
        if (refinement.ConstraintsReplaced != null)
        {
            foreach (var replacement in refinement.ConstraintsReplaced)
            {
                if (replacement == null) continue;
                updatedConstraints.RemoveAll(c => string.Equals(c.Attribute, replacement.OldAttribute, StringComparison.OrdinalIgnoreCase) ||
                                                  (!string.IsNullOrWhiteSpace(replacement.OldValue) && string.Equals(c.Value, replacement.OldValue, StringComparison.OrdinalIgnoreCase)));
                if (replacement.NewConstraint != null && !updatedConstraints.Any(c => string.Equals(c.Attribute, replacement.NewConstraint.Attribute, StringComparison.OrdinalIgnoreCase) && string.Equals(c.Value, replacement.NewConstraint.Value, StringComparison.OrdinalIgnoreCase)))
                {
                    updatedConstraints.Add(replacement.NewConstraint with { SourceTurn = newTurnCount });
                }
            }
        }

        // Add added constraints
        if (refinement.ConstraintsAdded != null)
        {
            foreach (var added in refinement.ConstraintsAdded)
            {
                if (added == null) continue;
                updatedConstraints.RemoveAll(c => AreConstraintsConflicting(c, added));
                if (!updatedConstraints.Any(c => string.Equals(c.Attribute, added.Attribute, StringComparison.OrdinalIgnoreCase) &&
                                                 string.Equals(c.Value, added.Value, StringComparison.OrdinalIgnoreCase) &&
                                                 string.Equals(c.Operator, added.Operator, StringComparison.OrdinalIgnoreCase)))
                {
                    updatedConstraints.Add(added with { SourceTurn = newTurnCount });
                }
            }
        }

        // If refinement has explicit active constraints, reconcile them against updated constraints:
        // Conflicting constraints (e.g. replacing a single value or an old bound) are removed, while compatible range bounds remain!
        foreach (var active in refinementConstraints)
        {
            if (active == null) continue;
            updatedConstraints.RemoveAll(c => AreConstraintsConflicting(c, active));

            if (!updatedConstraints.Any(c => string.Equals(c.Attribute, active.Attribute, StringComparison.OrdinalIgnoreCase) &&
                                             string.Equals(c.Value, active.Value, StringComparison.OrdinalIgnoreCase) &&
                                             string.Equals(c.Operator, active.Operator, StringComparison.OrdinalIgnoreCase)))
            {
                updatedConstraints.Add(active with { SourceTurn = newTurnCount });
            }
        }

        // 3. Candidate set update
        CandidateSet? updatedCandidateSet = currentState.CandidateSet;
        if (refinement.CandidateSet != null && refinement.CandidateSet.Count > 0)
        {
            updatedCandidateSet = new CandidateSet("entity", refinement.CandidateSet, newTurnCount);
        }

        // 4. Validated and Derived facts (bounded to recent 20)
        var newValidated = ExtractValidatedFacts(evidenceClaims ?? new List<EvidenceClaim>(), mergedEntities, newTurnCount);
        var mergedValidated = new List<ConversationFact>(currentState.ValidatedFacts ?? new List<ConversationFact>());
        foreach (var fact in newValidated)
        {
            if (!mergedValidated.Any(f => string.Equals(f.Attribute, fact.Attribute, StringComparison.OrdinalIgnoreCase) && string.Equals(f.Value, fact.Value, StringComparison.OrdinalIgnoreCase)))
            {
                mergedValidated.Add(fact);
            }
        }
        if (mergedValidated.Count > 20)
        {
            mergedValidated = mergedValidated.TakeLast(20).ToList();
        }

        var newDerived = ExtractDerivedFacts(evidenceClaims ?? new List<EvidenceClaim>(), mergedEntities, newTurnCount);
        var mergedDerived = new List<ConversationFact>(currentState.DerivedFacts ?? new List<ConversationFact>());
        foreach (var fact in newDerived)
        {
            if (!mergedDerived.Any(f => string.Equals(f.Attribute, fact.Attribute, StringComparison.OrdinalIgnoreCase) && string.Equals(f.Value, fact.Value, StringComparison.OrdinalIgnoreCase)))
            {
                mergedDerived.Add(fact);
            }
        }
        if (mergedDerived.Count > 10)
        {
            mergedDerived = mergedDerived.TakeLast(10).ToList();
        }

        return new ConversationState(
            ConversationId: currentState.ConversationId,
            Topic: currentState.Topic,
            ActiveEntities: mergedEntities,
            ActiveConstraints: updatedConstraints,
            CandidateSet: updatedCandidateSet,
            ValidatedFacts: mergedValidated,
            DerivedFacts: mergedDerived,
            UnresolvedReferences: new List<string>(),
            LastIntent: safeIntent,
            LastEffectiveQuestion: effectiveQuestion,
            TopicVersion: currentState.TopicVersion,
            TurnCount: newTurnCount,
            OwnerUserId: currentState.OwnerUserId
        );
    }

    private static List<ConversationFact> ExtractValidatedFacts(
        List<EvidenceClaim> evidenceClaims,
        List<ConversationEntity> activeEntities,
        int turnNumber
    )
    {
        var facts = new List<ConversationFact>();
        if (evidenceClaims == null) return facts;

        foreach (var claim in evidenceClaims.Where(c => c.Status == "SUPPORTED"))
        {
            facts.Add(new ConversationFact(
                Attribute: claim.Claim,
                Value: claim.Claim,
                Status: ConversationFactStatus.RetrievedFact,
                SourceId: claim.Sources?.FirstOrDefault(),
                ChunkId: null,
                SourceTurn: turnNumber,
                DerivationNotes: claim.Reason,
                EntityName: activeEntities.FirstOrDefault()?.Name
            ));
        }

        return facts;
    }

    private static List<ConversationFact> ExtractDerivedFacts(
        List<EvidenceClaim> evidenceClaims,
        List<ConversationEntity> activeEntities,
        int turnNumber
    )
    {
        var facts = new List<ConversationFact>();
        if (evidenceClaims == null) return facts;

        foreach (var claim in evidenceClaims.Where(c => c.Status == "DERIVED"))
        {
            facts.Add(new ConversationFact(
                Attribute: claim.Claim,
                Value: claim.Claim,
                Status: ConversationFactStatus.DerivedFact,
                SourceId: claim.Sources?.FirstOrDefault(),
                ChunkId: null,
                SourceTurn: turnNumber,
                DerivationNotes: claim.Reason,
                EntityName: activeEntities.FirstOrDefault()?.Name
            ));
        }

        return facts;
    }

    private static bool AreConstraintsConflicting(ConversationConstraint existing, ConversationConstraint incoming)
    {
        if (!string.Equals(existing.Attribute, incoming.Attribute, StringComparison.OrdinalIgnoreCase))
            return false;

        var op1 = (existing.Operator ?? "eq").Trim().ToLowerInvariant();
        var op2 = (incoming.Operator ?? "eq").Trim().ToLowerInvariant();

        bool isLowerBound(string op) => op is ">=" or ">" or "gte" or "gt" or "min";
        bool isUpperBound(string op) => op is "<=" or "<" or "lte" or "lt" or "max";

        // Lower bound and upper bound for the same attribute are complementary range bounds, not conflicting!
        if ((isLowerBound(op1) && isUpperBound(op2)) || (isUpperBound(op1) && isLowerBound(op2)))
        {
            return false;
        }

        // Two lower bounds conflict: incoming replaces existing
        if (isLowerBound(op1) && isLowerBound(op2))
        {
            return true;
        }

        // Two upper bounds conflict: incoming replaces existing
        if (isUpperBound(op1) && isUpperBound(op2))
        {
            return true;
        }

        // Equality/exact match conflicts if value or operator differ
        return !string.Equals(existing.Value, incoming.Value, StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(op1, op2, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IEnumerable<DocumentChunk>> PerformHybridSearchAsync(string query, List<string> productCodes, IVectorStore vectorStore, IDocumentRepository? repository)
    {
        var expandedQuery = ElectricalQueryExpander.Expand(query);
        var semanticSearchTask = vectorStore.SearchAsync(expandedQuery);
        var exactDocsTask = repository != null
            ? repository.GetDocumentsByArticleIdsAsync(productCodes)
            : Task.FromResult<IEnumerable<Document>>(Enumerable.Empty<Document>());
        var bm25SearchTask = _ftsStore != null
            ? _ftsStore.SearchAsync(expandedQuery, limit: 15)
            : Task.FromResult<IEnumerable<DocumentChunk>>(Enumerable.Empty<DocumentChunk>());

        await Task.WhenAll(semanticSearchTask, exactDocsTask, bm25SearchTask);

        var vectorChunks = semanticSearchTask.Result.ToList();
        var bm25Chunks = bm25SearchTask.Result.ToList();

        // 1. Fuse Semantic Vector Search and SQLite FTS5 BM25 Search using Reciprocal Rank Fusion (RRF)
        var fusedChunks = ReciprocalRankFusion.Fuse(vectorChunks, bm25Chunks, k: 60, maxResults: 15);

        // 2. Pin deterministic product code matches to the top
        var exactDocs = exactDocsTask.Result.ToList();
        if (exactDocs.Count == 0 && repository != null)
        {
            var filter = ElectricalQueryExpander.ExtractVoltageFilter(query);
            var reqDiameter = DimensionalQueryExpander.ExtractRequestedDiameter(query);
            var reqWatts = DimensionalQueryExpander.ExtractRequestedMinWatts(query);

            if (filter != null)
            {
                var filteredDocs = (await repository.GetDocumentsByElectricalFilterAsync(filter.RequiredPhase, filter.TargetVoltage)).ToList();

                // If user specified a diameter (e.g. Ø400), candidate documents MUST match that diameter!
                // Never pin irrelevant Ø710/Ø800 documents when the user specifically requested Ø400.
                if (reqDiameter.HasValue)
                {
                    filteredDocs = filteredDocs.Where(d => d.DiameterMm.HasValue && Math.Abs(d.DiameterMm.Value - reqDiameter.Value) <= 5).ToList();
                }

                // If user specified minimum wattage (e.g. minimum 450W), filter accordingly
                if (reqWatts.HasValue)
                {
                    filteredDocs = filteredDocs.Where(d => !d.PowerWatts.HasValue || d.PowerWatts.Value >= reqWatts.Value).ToList();
                }

                exactDocs = filteredDocs;
            }
            else if (reqDiameter.HasValue)
            {
                // Diameter-only query without explicit electrical filter
                var allRepoDocs = await repository.GetAllDocumentsAsync();
                exactDocs = allRepoDocs
                    .Where(d => d.DiameterMm.HasValue && Math.Abs(d.DiameterMm.Value - reqDiameter.Value) <= 5)
                    .ToList();
            }
        }

        if (exactDocs.Count > 0)
        {
            var firstDocChunksTask = exactDocs.Select(async doc =>
            {
                var chunks = (await vectorStore.GetChunksByDocumentAndIndicesAsync(doc.Id, new[] { 0, 1, 2, 3 })).ToList();
                if (chunks.Count == 0)
                {
                    var allDocChunks = (await vectorStore.GetAllChunksByDocumentIdAsync(doc.Id)).ToList();
                    chunks = allDocChunks.Take(4).ToList();
                }
                return (IEnumerable<DocumentChunk>)chunks;
            });
            var exactChunksArrays = await Task.WhenAll(firstDocChunksTask);
            var exactChunks = exactChunksArrays.SelectMany(x => x).ToList();

            for (int i = exactChunks.Count - 1; i >= 0; i--)
            {
                var chunk = exactChunks[i];
                fusedChunks.RemoveAll(c => c.Id == chunk.Id);
                fusedChunks.Insert(0, chunk);
            }
        }

        return fusedChunks;
    }

    private List<string> GetTargetProductCodesForComposer(List<string> initialCodes, object? workflowData)
    {
        var targetCodes = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCode(string? code)
        {
            if (!string.IsNullOrWhiteSpace(code) && seen.Add(code))
            {
                targetCodes.Add(code);
            }
        }

        if (workflowData is CompatibilityResult compat)
        {
            // 1. Top matched database candidates in rank order (best drop-in replacement first, max 3)
            if (compat.ReplacementAnalysis != null)
            {
                var sourceCode = compat.ReplacementAnalysis.SourceProduct?.CleanCode;
                var sourceDiam = compat.ReplacementAnalysis.SourceProduct?.ImpellerDiameterMm;
                var sourceDir = compat.ReplacementAnalysis.SourceProduct?.AirflowDirection;
                var prefix6 = sourceCode?.Length >= 6 ? sourceCode.Substring(0, 6) : sourceCode;

                string? directOppositeCode = null;
                if (sourceCode != null && sourceCode.Length >= 8)
                {
                    char lastChar = sourceCode[^1];
                    if (char.IsDigit(lastChar))
                    {
                        int lastDigit = lastChar - '0';
                        int flipped = (lastDigit % 2 == 1) ? (lastDigit + 1) : Math.Max(1, lastDigit - 1);
                        directOppositeCode = sourceCode[..^1] + flipped;
                    }
                }

                if (!string.IsNullOrWhiteSpace(directOppositeCode))
                {
                    AddCode(directOppositeCode);
                }

                foreach (var m in compat.ReplacementAnalysis.MatchedDatabaseCandidates.Take(3))
                {
                    AddCode(m.CleanCode);
                    AddCode(m.RawCode);
                }

                // Prioritize candidates with opposite airflow direction and matching diameter / series prefix
                var sortedIncompatible = compat.ReplacementAnalysis.IncompatibleDatabaseCandidates
                    .Where(incomp => incomp.ProductB != null)
                    .OrderByDescending(incomp => !string.IsNullOrWhiteSpace(directOppositeCode) &&
                                                (string.Equals(incomp.ProductB.CleanCode, directOppositeCode, StringComparison.OrdinalIgnoreCase) ||
                                                 string.Equals(incomp.ProductB.RawCode, directOppositeCode, StringComparison.OrdinalIgnoreCase)))
                    .ThenByDescending(incomp => !string.IsNullOrWhiteSpace(prefix6) && incomp.ProductB.CleanCode.StartsWith(prefix6, StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(incomp => sourceDir.HasValue && incomp.ProductB.AirflowDirection != sourceDir.Value)
                    .ThenByDescending(incomp => sourceDiam.HasValue && incomp.ProductB.ImpellerDiameterMm == sourceDiam.Value)
                    .Take(3);

                foreach (var incomp in sortedIncompatible)
                {
                    AddCode(incomp.ProductB?.CleanCode);
                    AddCode(incomp.ProductB?.RawCode);
                }
            }

            // 2. Original queried source model code(s) and their 6-char series prefix (e.g. A4E300)
            if (initialCodes != null)
            {
                foreach (var code in initialCodes)
                {
                    AddCode(code);
                    if (!string.IsNullOrWhiteSpace(code) && code.Length >= 6)
                    {
                        AddCode(code.Substring(0, 6));
                    }
                }
            }

            if (compat.EbmEvaluation != null)
            {
                AddCode(compat.EbmEvaluation.ProductA?.CleanCode);
                AddCode(compat.EbmEvaluation.ProductB?.CleanCode);
            }
        }
        else if (workflowData is ComparisonResult compResult)
        {
            if (initialCodes != null)
            {
                foreach (var code in initialCodes) AddCode(code);
            }
            if (compResult.EbmEvaluation != null)
            {
                AddCode(compResult.EbmEvaluation.ProductA?.CleanCode);
                AddCode(compResult.EbmEvaluation.ProductB?.CleanCode);
            }
        }
        else if (initialCodes != null)
        {
            foreach (var code in initialCodes) AddCode(code);
        }

        return targetCodes;
    }

    private static List<DocumentChunk> SelectChunksForComposerAndCitations(List<DocumentChunk> allChunks, List<string> targetProductCodes, int maxChunks = 8)
    {
        if (allChunks == null || allChunks.Count == 0)
        {
            return new List<DocumentChunk>();
        }

        if (targetProductCodes == null || targetProductCodes.Count == 0)
        {
            return allChunks.Count > maxChunks ? allChunks.Take(maxChunks).ToList() : allChunks;
        }

        static bool ChunkMatchesCode(DocumentChunk chunk, string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return false;

            // Direct match
            if ((chunk.FileName != null && chunk.FileName.Contains(code, StringComparison.OrdinalIgnoreCase)) ||
                (chunk.ArticleId != null && chunk.ArticleId.Contains(code, StringComparison.OrdinalIgnoreCase)) ||
                (chunk.Text != null && chunk.Text.Contains(code, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            // Normalized match without hyphens (e.g. K3G355PI9302 vs K3G355-PI93-02)
            var cleanCode = code.Replace("-", "").Trim();
            if (!string.IsNullOrWhiteSpace(cleanCode))
            {
                if (chunk.FileName != null && chunk.FileName.Replace("-", "").Contains(cleanCode, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (chunk.ArticleId != null && chunk.ArticleId.Replace("-", "").Contains(cleanCode, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (chunk.Text != null && chunk.Text.Replace("-", "").Contains(cleanCode, StringComparison.OrdinalIgnoreCase))
                    return true;

                // Standard 12-char hyphenated format match
                if (cleanCode.Length == 12)
                {
                    var hyphenated = $"{cleanCode[..6]}-{cleanCode.Substring(6, 4)}-{cleanCode[10..]}";
                    if (chunk.FileName != null && chunk.FileName.Contains(hyphenated, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (chunk.Text != null && chunk.Text.Contains(hyphenated, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        // When multiple product codes are involved (e.g. comparison or replacement candidates),
        // ensure equitable, balanced representation so no single product monopolizes all slots.
        if (targetProductCodes.Count > 1)
        {
            var selectedChunks = new List<DocumentChunk>();
            var seenChunkIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var perProductBudget = Math.Max(2, maxChunks / targetProductCodes.Count);

            foreach (var code in targetProductCodes)
            {
                if (selectedChunks.Count >= maxChunks)
                    break;

                var currentBudget = Math.Min(perProductBudget, maxChunks - selectedChunks.Count);
                var codeMatches = allChunks
                    .Where(c => !seenChunkIds.Contains(c.Id) && ChunkMatchesCode(c, code))
                    .Take(currentBudget)
                    .ToList();

                foreach (var match in codeMatches)
                {
                    if (seenChunkIds.Add(match.Id))
                    {
                        selectedChunks.Add(match);
                        if (selectedChunks.Count >= maxChunks)
                            break;
                    }
                }
            }

            // If slots remain, fill with remaining matching chunks from target products in order
            if (selectedChunks.Count < maxChunks)
            {
                var remainingBudget = maxChunks - selectedChunks.Count;
                var remainingMatches = allChunks
                    .Where(c => !seenChunkIds.Contains(c.Id) && targetProductCodes.Any(code => ChunkMatchesCode(c, code)))
                    .Take(remainingBudget)
                    .ToList();

                foreach (var extra in remainingMatches)
                {
                    if (seenChunkIds.Add(extra.Id))
                    {
                        selectedChunks.Add(extra);
                        if (selectedChunks.Count >= maxChunks)
                            break;
                    }
                }
            }

            if (selectedChunks.Count > 0)
            {
                return selectedChunks.Take(maxChunks).ToList();
            }
        }

        // Single product code or fallback: prioritize chunks referencing target codes
        var matchingChunks = allChunks
            .Where(chunk => targetProductCodes.Any(code => ChunkMatchesCode(chunk, code)))
            .GroupBy(c => c.Id)
            .Select(g => g.First())
            .Take(maxChunks)
            .ToList();

        if (matchingChunks.Count > 0)
        {
            return matchingChunks;
        }

        return allChunks.Take(maxChunks).ToList();
    }

    private List<EvidenceClaim> ExtractDomainEvidenceClaims(object? workflowData, InputGovernorResult govResult)
    {
        var claims = new List<EvidenceClaim>();

        if (workflowData is CompatibilityResult compatResult)
        {
            if (compatResult.ReplacementAnalysis != null)
            {
                var src = compatResult.ReplacementAnalysis.SourceProduct;
                claims.Add(new EvidenceClaim(
                    Claim: $"{src.RawCode}: {src.FanTypeDescription}, {src.MotorDescription}, Ø{src.ImpellerDiameterMm}mm, {src.AirflowDescription}",
                    Status: "SUPPORTED",
                    Reason: "Deterministically decoded from ebm-papst product code via EbmProductCodeParser.",
                    Sources: new List<string> { "ebm-papst Typenøgle" }
                ));

                if (compatResult.ReplacementAnalysis.TheoreticalPatterns != null)
                {
                    foreach (var theo in compatResult.ReplacementAnalysis.TheoreticalPatterns)
                    {
                        claims.Add(new EvidenceClaim(
                            Claim: $"Anbefalet serieerstatning: {theo.PatternType} ({theo.SuggestedModelOrPrefix}) - {theo.Description}",
                            Status: "DERIVED",
                            Reason: string.Join("; ", theo.Requirements ?? new List<string>()),
                            Sources: new List<string> { "ebm-papst Series Conventions" }
                        ));
                    }
                }
            }

            if (compatResult.EbmEvaluation != null)
            {
                var eval = compatResult.EbmEvaluation;
                claims.Add(new EvidenceClaim(
                    Claim: $"{eval.ProductA.RawCode}: {eval.ProductA.FanTypeDescription}, {eval.ProductA.MotorDescription}, Ø{eval.ProductA.ImpellerDiameterMm}mm, {eval.ProductA.AirflowDescription}",
                    Status: "SUPPORTED",
                    Reason: "Deterministically decoded from ebm-papst product code.",
                    Sources: new List<string> { "ebm-papst Typenøgle" }
                ));
                claims.Add(new EvidenceClaim(
                    Claim: $"{eval.ProductB.RawCode}: {eval.ProductB.FanTypeDescription}, {eval.ProductB.MotorDescription}, Ø{eval.ProductB.ImpellerDiameterMm}mm, {eval.ProductB.AirflowDescription}",
                    Status: "SUPPORTED",
                    Reason: "Deterministically decoded from ebm-papst product code.",
                    Sources: new List<string> { "ebm-papst Typenøgle" }
                ));
                foreach (var diff in eval.Differences)
                {
                    claims.Add(new EvidenceClaim(
                        Claim: $"{diff.Dimension}: {diff.ValueA} vs {diff.ValueB}",
                        Status: diff.IsCriticalIncompatibility ? "CONFLICTING" : "SUPPORTED",
                        Reason: diff.Explanation,
                        Sources: new List<string> { "ebm-papst Domain Comparison" }
                    ));
                }
            }

            if (compatResult.Checks != null)
            {
                foreach (var check in compatResult.Checks)
                {
                    var status = check.Status == "INCOMPATIBLE" ? "CONFLICTING" :
                                 (check.Status == "COMPATIBLE" ? "SUPPORTED" : "DERIVED");
                    claims.Add(new EvidenceClaim(
                        Claim: $"{check.Dimension}: {check.SourceValue} vs {check.TargetRequirement}",
                        Status: status,
                        Reason: check.Reason,
                        Sources: new List<string> { "ebm-papst Domain Specifications" }
                    ));
                }
            }
        }
        else if (workflowData is ComparisonResult compResult)
        {
            if (compResult.EbmEvaluation != null)
            {
                var eval = compResult.EbmEvaluation;
                claims.Add(new EvidenceClaim(
                    Claim: $"{eval.ProductA.RawCode}: {eval.ProductA.FanTypeDescription}, {eval.ProductA.MotorDescription}, Ø{eval.ProductA.ImpellerDiameterMm}mm, {eval.ProductA.AirflowDescription}",
                    Status: "SUPPORTED",
                    Reason: "Deterministically decoded from ebm-papst product code via EbmProductCodeParser.",
                    Sources: new List<string> { "ebm-papst Typenøgle" }
                ));
                claims.Add(new EvidenceClaim(
                    Claim: $"{eval.ProductB.RawCode}: {eval.ProductB.FanTypeDescription}, {eval.ProductB.MotorDescription}, Ø{eval.ProductB.ImpellerDiameterMm}mm, {eval.ProductB.AirflowDescription}",
                    Status: "SUPPORTED",
                    Reason: "Deterministically decoded from ebm-papst product code via EbmProductCodeParser.",
                    Sources: new List<string> { "ebm-papst Typenøgle" }
                ));
                foreach (var diff in eval.Differences)
                {
                    claims.Add(new EvidenceClaim(
                        Claim: $"{diff.Dimension}: {diff.ValueA} vs {diff.ValueB}",
                        Status: diff.IsCriticalIncompatibility ? "CONFLICTING" : "SUPPORTED",
                        Reason: diff.Explanation,
                        Sources: new List<string> { "ebm-papst Domain Comparison" }
                    ));
                }
            }

            if (compResult.Entities != null)
            {
                foreach (var entity in compResult.Entities)
                {
                    foreach (var attr in entity.Value.Attributes)
                    {
                        claims.Add(new EvidenceClaim(
                            Claim: $"{entity.Key} {attr.Key}: {attr.Value.Value}",
                            Status: "SUPPORTED",
                            Reason: $"Extracted from {attr.Value.Source}",
                            Sources: new List<string> { attr.Value.Source }
                        ));
                    }
                }
            }
        }
        else if (workflowData is CatalogOverviewResult catResult)
        {
            claims.Add(new EvidenceClaim(
                Claim: $"System catalog contains {catResult.TotalModels} ventilator models across {catResult.TotalDocuments} datasheets.",
                Status: "SUPPORTED",
                Reason: "Deterministically indexed from documents and product codes via EbmProductCodeParser.",
                Sources: new List<string> { "Document Catalog" }
            ));
        }

        if (govResult?.ParsedEbmProducts != null && govResult.ParsedEbmProducts.Count > 0)
        {
            foreach (var prod in govResult.ParsedEbmProducts)
            {
                var claimText = $"{prod.RawCode}: {prod.FanTypeDescription}, {prod.MotorDescription}, Ø{prod.ImpellerDiameterMm}mm, {prod.AirflowDescription}";
                if (!claims.Any(c => c.Claim == claimText))
                {
                    claims.Add(new EvidenceClaim(
                        Claim: claimText,
                        Status: "SUPPORTED",
                        Reason: "Deterministically decoded from ebm-papst product code via EbmProductCodeParser.",
                        Sources: new List<string> { "ebm-papst Typenøgle" }
                    ));
                }
            }
        }

        return claims;
    }
}

public class AnswerComposerException : Exception
{
    public AnswerComposerException(string message) : base(message) { }
}

