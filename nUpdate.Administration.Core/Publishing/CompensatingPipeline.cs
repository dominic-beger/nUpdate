namespace nUpdate.Administration.Core.Publishing;

/// <summary>
///     Runs steps in order. When a step fails, the compensations of the completed steps run in reverse order, and the
///     original exception is rethrown (with compensation failures attached as an aggregate's inner exceptions). A step
///     that does several things (one per platform, for example) can ask for its own compensation to run as well when it
///     fails half-way.
/// </summary>
public sealed class CompensatingPipeline
{
    private readonly List<PipelineStep> _steps = [];

    public IReadOnlyList<PipelineStep> Steps => _steps;

    /// <param name="name">The name shown in the progress and in a <see cref="PipelineException" />.</param>
    /// <param name="execute">The work of the step.</param>
    /// <param name="compensate">Undoes the step, or <c>null</c> when there is nothing to undo.</param>
    /// <param name="compensatesOwnFailure">Whether <paramref name="compensate" /> also runs when this step itself fails, which it then must cope with.</param>
    public CompensatingPipeline Add(string name, Func<CancellationToken, Task> execute, Func<Task>? compensate = null,
        bool compensatesOwnFailure = false)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return Add(name, (_, ct) => execute(ct), compensate, compensatesOwnFailure);
    }

    /// <summary>Adds a step that reports how far it is, from 0 to 100, through the progress it is given.</summary>
    /// <inheritdoc cref="Add(string, Func{CancellationToken, Task}, Func{Task}?, bool)" />
    public CompensatingPipeline Add(string name, Func<IProgress<double>, CancellationToken, Task> execute,
        Func<Task>? compensate = null, bool compensatesOwnFailure = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(execute);
        _steps.Add(new PipelineStep(name, execute, compensate, compensatesOwnFailure));
        return this;
    }

    /// <exception cref="PipelineException">A step failed; see <see cref="PipelineException.FailedStep" />.</exception>
    public async Task RunAsync(IProgress<PipelineProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var completed = new Stack<PipelineStep>();
        for (var i = 0; i < _steps.Count; i++)
        {
            var step = _steps[i];
            progress?.Report(new PipelineProgress(step.Name, i, _steps.Count));
            var index = i;
            var running = true;
            // A report that arrives after the step would overwrite the text of the next one.
            IProgress<double> stepProgress = new Reporter<double>(percentage =>
            {
                if (running)
                    progress?.Report(new PipelineProgress(step.Name, index, _steps.Count, percentage));
            });
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await step.Execute(stepProgress, cancellationToken).ConfigureAwait(false);
                running = false;
                completed.Push(step);
            }
            catch (Exception ex)
            {
                running = false;
                if (step.CompensatesOwnFailure)
                    completed.Push(step);
                var compensationErrors = new List<Exception>();
                while (completed.Count > 0)
                {
                    var done = completed.Pop();
                    if (done.Compensate is null)
                        continue;
                    try
                    {
                        await done.Compensate().ConfigureAwait(false);
                    }
                    catch (Exception compensationError)
                    {
                        compensationErrors.Add(compensationError);
                    }
                }

                throw new PipelineException(step.Name, ex, compensationErrors);
            }
        }

        progress?.Report(new PipelineProgress("Done", _steps.Count, _steps.Count));
    }
}

public sealed class PipelineStep(
    string name,
    Func<IProgress<double>, CancellationToken, Task> execute,
    Func<Task>? compensate,
    bool compensatesOwnFailure = false)
{
    public string Name { get; } = name;

    /// <summary>The work of the step; it may report its own progress from 0 to 100.</summary>
    public Func<IProgress<double>, CancellationToken, Task> Execute { get; } = execute;

    public Func<Task>? Compensate { get; } = compensate;

    /// <summary>Whether <see cref="Compensate" /> also runs when this step fails.</summary>
    public bool CompensatesOwnFailure { get; } = compensatesOwnFailure;
}

public sealed class PipelineProgress(string stepName, int stepIndex, int stepCount, double? stepPercentage = null)
{
    public string StepName { get; } = stepName ?? throw new ArgumentNullException(nameof(stepName));

    public int StepIndex { get; } = stepIndex;

    public int StepCount { get; } = stepCount;

    /// <summary>How far the running step is, from 0 to 100, when it reports that (an upload does); else <c>null</c>.</summary>
    public double? StepPercentage { get; } = stepPercentage is { } value ? Math.Clamp(value, 0, 100) : null;

    /// <summary>How far the whole pipeline is, from 0 to 100, counting the part of the running step.</summary>
    public double Percentage => StepCount == 0 ? 100 : 100.0 * (StepIndex + (StepPercentage ?? 0) / 100) / StepCount;

    /// <summary>The step name, with the step's percentage when it reports one: "Uploading the package… 42 %".</summary>
    public string Text => StepPercentage is { } percentage
        ? $"{StepName}… {Math.Floor(percentage).ToString("0", System.Globalization.CultureInfo.InvariantCulture)} %"
        : StepName;
}

/// <summary>An <see cref="IProgress{T}" /> that reports on the calling thread, unlike <see cref="Progress{T}" />.</summary>
internal sealed class Reporter<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

public class PipelineException : Exception
{
    public PipelineException()
    {
    }

    public PipelineException(string message)
        : base(message)
    {
    }

    public PipelineException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public PipelineException(string failedStep, Exception cause, IReadOnlyList<Exception> compensationErrors)
        : base($"The step \"{failedStep}\" failed: {cause.Message}", cause)
    {
        FailedStep = failedStep;
        CompensationErrors = compensationErrors;
    }

    public string? FailedStep { get; }

    /// <summary>Errors that happened while undoing the completed steps; empty when the rollback was clean.</summary>
    public IReadOnlyList<Exception> CompensationErrors { get; } = [];
}
