using Boundwright.Contracts.Llm;

namespace Boundwright.LlmGateway;

/// <summary>
/// The provider-stream end of the Gateway. Opening a stream and pumping its events are separate
/// types from <see cref="GatewayService"/> because each is one job with its own error handling:
/// the service should decide *what* a failure means for the budget, not enumerate provider bytes.
/// SPEC LLM-04.
/// </summary>
internal static class ProviderStream
{
    /// <summary>
    /// Opens the provider stream, or answers the ways opening can fail. Returns the response to read
    /// on success, or the <see cref="GatewayOutcome"/> the caller returns unchanged — so the charge
    /// for a request the provider never produced a stream for is recorded here, once, next to the
    /// failure that caused it.
    /// </summary>
    /// <remarks>
    /// A cancellation the caller caused is rethrown rather than answered: the request is over and
    /// the endpoint must not try to write a status to a connection that is gone. Any other timeout
    /// is the provider's, so it charges and answers 502. A transport failure answers 502 for the
    /// same reason and because nothing has reached the client yet. SPEC LLM-03, LLM-04.
    /// </remarks>
    internal static async Task<OpenStreamResult> OpenAsync(
        IProviderClient provider,
        RequestScope scope,
        string requestId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            var stream = await provider
                .StreamAsync(
                    new ProviderRequest { Body = scope.Request.Body, Stream = true },
                    cancellationToken)
                .ConfigureAwait(false);

            return new OpenStreamResult.Opened(stream);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await scope.ChargeReservedAsync(ModelRequestStatus.Cancelled, now).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            await scope.ChargeReservedAsync(ModelRequestStatus.ProviderError, now).ConfigureAwait(false);

            return new OpenStreamResult.Failed(
                GatewayOutcome.Refused(
                    StatusCodes.Status502BadGateway,
                    "The model provider did not answer in time.",
                    ModelAccessDenial.None,
                    requestId));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // HttpClient usually wraps a failed body read in HttpRequestException, but not always —
            // the stream reader can surface an IOException directly. Either way nothing reached the
            // client yet, so this is a 502 rather than an unhandled 500.
            await scope.ChargeReservedAsync(ModelRequestStatus.ProviderError, now).ConfigureAwait(false);

            return new OpenStreamResult.Failed(
                GatewayOutcome.Refused(
                    StatusCodes.Status502BadGateway,
                    "The model provider could not be reached.",
                    ModelAccessDenial.None,
                    requestId));
        }
    }

    /// <summary>
    /// Forwards the provider's events to the sink and reports how the sequence ended. It decides
    /// nothing about money: the caller reads <see cref="StreamRun.Ending"/> and
    /// <see cref="StreamRun.Started"/> and picks the ending, so the settle-or-charge rule lives in
    /// one place. SPEC LLM-04, ADR-0016.
    /// </summary>
    /// <remarks>
    /// The sequence owns the upstream connection, so enumeration must stop as soon as the provider's
    /// end marker arrives rather than when the socket happens to close — that disposal is what stops
    /// the provider generating work nothing reads, and it is also what keeps a reset after a complete
    /// answer from charging it. SPEC LLM-04.
    /// </remarks>
    internal static async Task<StreamRun> PumpAsync(
        IAsyncEnumerable<ProviderStreamEvent> events,
        IGatewayStreamSink sink,
        CancellationToken cancellationToken)
    {
        var pump = new StreamPump(sink, cancellationToken);

        try
        {
            await using var enumerator = events.GetAsyncEnumerator(cancellationToken);

            while (true)
            {
                var ending = await pump.StepAsync(enumerator).ConfigureAwait(false);

                if (ending is { } stopped)
                {
                    return pump.Finish(stopped);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return pump.Finish(StreamEnding.ClientDisconnected);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            return pump.Finish(StreamEnding.Broken);
        }
    }

    /// <summary>
    /// The state one pass over the provider's events carries — whether the response is committed and
    /// the usage seen so far — with the per-event decision as one method. Holding the two facts here
    /// rather than in locals is what keeps the loop a loop instead of a nest of conditions.
    /// </summary>
    private sealed class StreamPump(IGatewayStreamSink sink, CancellationToken cancellationToken)
    {
        private bool _started;
        private ChatCompletionUsage? _observedUsage;

        /// <summary>
        /// Takes one event from the provider and writes it, or reports the ending that stopped the
        /// sequence. Null means "there is another event to take", so the caller loops.
        /// </summary>
        internal async Task<StreamEnding?> StepAsync(IAsyncEnumerator<ProviderStreamEvent> enumerator)
        {
            var read = await TryReadAsync(enumerator).ConfigureAwait(false);

            if (read.Ending is { } ending)
            {
                return ending;
            }

            if (read.Event is not { } current)
            {
                return StreamEnding.Completed;
            }

            _observedUsage = current.Usage ?? _observedUsage;

            if (current.IsTruncated)
            {
                // The body ended mid-event, so it is not a completed answer. The partial frame is
                // dropped rather than written: half an event would leave the client's parser in a
                // state it cannot finish.
                return StreamEnding.Broken;
            }

            return await DeliverAsync(current).ConfigureAwait(false);
        }

        internal StreamRun Finish(StreamEnding ending) => new(_started, _observedUsage, ending);

        /// <summary>
        /// Commits the response on the first event and writes the frame. A write that fails means the
        /// caller's connection is gone, so it ends the sequence rather than throwing.
        /// </summary>
        private async Task<StreamEnding?> DeliverAsync(ProviderStreamEvent current)
        {
            if (!_started)
            {
                // The first event is what commits the response, so a provider that fails before it
                // still gets an ordinary status rather than a half-started stream.
                await sink.StartAsync(cancellationToken).ConfigureAwait(false);
                _started = true;
            }

            if (!await TryWriteAsync(current.Data).ConfigureAwait(false))
            {
                return StreamEnding.ClientDisconnected;
            }

            return current.IsCompletion ? StreamEnding.Completed : null;
        }

        /// <summary>
        /// Reads the next event, telling the three ways a read can end apart: an event, the end of the
        /// sequence, or a failure that stopped it. <c>MoveNextAsync</c> is the only place a provider's
        /// stream can fail, so the classification belongs here rather than in the loop.
        /// </summary>
        private async Task<EventRead> TryReadAsync(IAsyncEnumerator<ProviderStreamEvent> enumerator)
        {
            try
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    return new EventRead(null, null);
                }

                return new EventRead(enumerator.Current, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new EventRead(null, StreamEnding.ClientDisconnected);
            }
            catch (OperationCanceledException)
            {
                // HttpClient's timeout also cancels the body read. Nothing about the caller changed, so
                // the provider failed mid-stream.
                return new EventRead(null, StreamEnding.Broken);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                // A truncated or reset response body surfaces from HttpClient as HttpIOException, which
                // derives from IOException rather than HttpRequestException. Both mean the provider
                // stopped mid-stream, so both charge and truncate.
                return new EventRead(null, StreamEnding.Broken);
            }
        }

        /// <summary>
        /// Writes one frame, or reports that the client is gone. A write can only fail because the
        /// caller's connection closed, so there is no second case to tell apart.
        /// </summary>
        private async Task<bool> TryWriteAsync(ReadOnlyMemory<byte> frame)
        {
            try
            {
                await sink.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// One step of the loop: either an event to forward, the end of the sequence, or the ending that
    /// stopped it. A closed result so the caller cannot read a missing event as "no more will come".
    /// </summary>
    private sealed record EventRead(ProviderStreamEvent? Event, StreamEnding? Ending);
}
