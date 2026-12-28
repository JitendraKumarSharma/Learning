using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Shop.Agents;

/// <summary>
/// Runs customer messages in the background, one at a time because a local model shares one CPU.
/// Each message is saved before it is queued, so work that was cut off is picked up at the next start.
/// </summary>
public sealed class RunService(IShopAssistant assistant, IRunStore store, ILogger<RunService> logger) : BackgroundService
{
    private const int MaxMessageLength = 500;
    private const int MaxAttempts = 3;

    // Nobody expects an order from this morning to appear now, so older work is closed instead.
    private static readonly TimeSpan ResumeWithin = TimeSpan.FromHours(1);

    private readonly Channel<AgentRun> _queue = Channel.CreateBounded<AgentRun>(20);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentRun>> _active = new();

    // Read before any new message can arrive, so that nothing is queued twice.
    private readonly IReadOnlyList<AgentRun> _interrupted = store.GetUnfinished();

    /// <summary>True while customers are waiting. Background agents then stay out of the way.</summary>
    public bool IsBusy => !_active.IsEmpty;

    public (AgentRun? Run, string? Error) Submit(string? message, string? email, string? conversationId)
    {
        message = message?.Trim();
        if (string.IsNullOrEmpty(message)) return (null, "Please tell me what you want to order or know.");
        if (message.Length > MaxMessageLength)
            return (null, $"The request is too long (maximum {MaxMessageLength} characters).");

        var run = new AgentRun
        {
            Message = message,
            Email = email,
            ConversationId = Guid.TryParse(conversationId, out var id) ? id.ToString("N") : Guid.NewGuid().ToString("N"),
        };
        store.Save(run);
        if (Enqueue(run)) return (run, null);

        Close(run, RunStatus.Failed, "The shop is very busy. Please try again in a few minutes.");
        return (null, "The shop is very busy. Please try again in a few minutes.");
    }

    /// <summary>Waits for the result. Cancelling only stops the waiting; the work itself goes on.</summary>
    public async Task<AgentRun> WaitAsync(AgentRun run, CancellationToken ct = default) =>
        _active.TryGetValue(run.Id, out var completion) ? await completion.Task.WaitAsync(ct) : store.Get(run.Id)!;

    // Queued before the app accepts requests, so interrupted work goes first.
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var run in _interrupted)
        {
            if (run.CreatedAt < DateTimeOffset.UtcNow - ResumeWithin || run.Attempts >= MaxAttempts || !Enqueue(run))
                Close(run, RunStatus.Failed, "This request was interrupted. Please send it again.");
            else
                logger.LogInformation("Continuing interrupted run {RunId}", run.Id);
        }
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var run in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            await ProcessAsync(run, stoppingToken);
            if (_active.TryRemove(run.Id, out var completion)) completion.TrySetResult(run);
        }
    }

    private async Task ProcessAsync(AgentRun run, CancellationToken stoppingToken)
    {
        run.Save = store.Save;
        run.Change(() => { run.Status = RunStatus.Running; run.Attempts++; });
        try
        {
            await assistant.ExecuteAsync(run, stoppingToken);
            run.Change(() => run.Status = RunStatus.Completed);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw; // left as Running, so the next start continues it
        }
        catch (ModelUnavailableException ex)
        {
            logger.LogError(ex, "The local model is unavailable");
            Close(run, RunStatus.Failed, "The assistant is unavailable. " + ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Run {RunId} failed", run.Id);
            Close(run, RunStatus.Failed, "Something went wrong. Please try again.");
        }
    }

    private bool Enqueue(AgentRun run)
    {
        _active[run.Id] = new TaskCompletionSource<AgentRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_queue.Writer.TryWrite(run)) return true;
        _active.TryRemove(run.Id, out _);
        return false;
    }

    private void Close(AgentRun run, RunStatus status, string message)
    {
        // Never say "no order" about a run that did place one.
        run.Save = store.Save;
        run.Change(() =>
        {
            run.Status = status;
            run.Reply = run.Reply?.Order?.Order is not null
                ? run.Reply
                : new AgentReply(AgentReplyKind.Unavailable, [message, "No order was placed."]);
        });
    }
}
