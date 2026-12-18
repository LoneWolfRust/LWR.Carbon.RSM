using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace RustServerMetrics;

/// <summary>
/// Drains the send buffer to InfluxDB in batches.
///
/// State machine (driven by <see cref="SendBufferLoop"/>, one request in flight at most):
///  - Idle: no coroutine running. <see cref="AddToSendBuffer"/> starts the loop.
///  - Sending: take a batch from the buffer (or reuse the held batch) and POST it.
///     * 2xx: batch done, failure streak and backoff reset. If paused, log "reachable again" once and resume.
///     * Retryable (network error, 5xx, 408, 429): keep the batch, wait the backoff
///       (1 s, 2 s, 4 s ... capped at 60 s, +/-10% jitter), then retry the same batch.
///       On the 3rd consecutive failure enter Paused and log one warning.
///     * Non-retryable (other 4xx / unexpected status): drop the batch, count its records as rejected,
///       log (throttled to one line + a 5 s summary), and continue with the next batch. A response like this
///       proves InfluxDB is reachable, so it also ends the failure streak / pause.
///  - Paused: same as the retry path, but only the held batch is attempted, once per backoff interval,
///    with no per-failure logging. New records keep buffering up to the cap.
/// </summary>
internal class ReportUploader : MonoBehaviour
{
    private const int SendBufferCapacity = 100000;
    private const int PauseAfterConsecutiveFailures = 3;
    private const float MaxBackoffSeconds = 60f;
    private const float JitterFraction = 0.1f;

    private enum SendOutcome
    {
        Success,
        Retryable,
        Rejected
    }

    private readonly Action _notifySubsequentRejectionsAction;

    private readonly Queue<string> _sendBuffer = new(SendBufferCapacity);
    private readonly StringBuilder _payloadBuilder = new();

    private bool _isRunning;
    private MetricsLogger _metricsLogger;
    private UnityWebRequest _activeRequest;

    private char[] _charBuffer = new char[8192 * 4];

    // The batch currently being sent / retried. Null when there is nothing held.
    private byte[] _heldBatch;
    private int _heldBatchRecords;

    // Retry / pause state
    private int _consecutiveFailures;
    private float _currentBackoffSeconds;
    private float _nextAttemptAt;
    private bool _paused;
    private float _pausedSince;
    private long _droppedBufferFullAtPause;
    private SendOutcome _lastOutcome;
    private string _lastFailureReason;

    // Cumulative counters since load
    private long _droppedBufferFull;
    private long _droppedRejected;
    private long _failedAttempts;
    private long _sentBatches;

    // Throttling of rejection (non-retryable HTTP error) messages
    private bool _throttleRejectionMessages;
    private uint _accumulatedRejections;

    private ushort BatchSize
    {
        get
        {
            var configVal = _metricsLogger.Configuration?.BatchSize ?? 1000;
            return configVal < 1000 ? (ushort)1000 : configVal;
        }
    }

    private bool DebugLogging => _metricsLogger.Configuration?.DebugLogging == true;

    public bool IsRunning => _isRunning;
    public int BufferSize => _sendBuffer.Count;
    public bool IsPaused => _paused;
    public float CurrentBackoffSeconds => _currentBackoffSeconds;
    public float SecondsUntilNextAttempt => _consecutiveFailures > 0 ? Mathf.Max(0f, _nextAttemptAt - Time.realtimeSinceStartup) : 0f;
    public int ConsecutiveFailures => _consecutiveFailures;
    public int HeldBatchRecords => _heldBatch != null ? _heldBatchRecords : 0;
    public long DroppedBufferFull => _droppedBufferFull;
    public long DroppedRejected => _droppedRejected;
    public long FailedAttempts => _failedAttempts;
    public long SentBatches => _sentBatches;

    public ReportUploader()
    {
        _notifySubsequentRejectionsAction = NotifySubsequentRejections;
    }

    private void Awake()
    {
        _metricsLogger = GetComponent<MetricsLogger>();
        if (_metricsLogger == null)
        {
            Debug.LogError("[ServerMetrics] ReportUploader failed to find the MetricsLogger component");
            Destroy(this);
        }
    }

    public void AddToSendBuffer(string payload)
    {
        if (_sendBuffer.Count >= SendBufferCapacity)
        {
            _sendBuffer.Dequeue();
            _droppedBufferFull++;
        }

        _sendBuffer.Enqueue(payload);

        if (!_isRunning)
        {
            StartCoroutine(SendBufferLoop());
        }
    }

    /// <summary>
    /// Skip the remaining backoff wait so the held batch is retried on the next frame
    /// (used after a configuration reload, e.g. a corrected URL or password).
    /// </summary>
    public void RetryNow()
    {
        _nextAttemptAt = 0f;
    }

    private IEnumerator SendBufferLoop()
    {
        _isRunning = true;
        yield return null;

        while (_isRunning)
        {
            if (_heldBatch == null)
            {
                if (_sendBuffer.Count == 0) break;
                TakeBatchFromBuffer();
            }

            // Backoff wait: polled per frame so a config reload can cut it short and nothing allocates.
            while (_consecutiveFailures > 0 && Time.realtimeSinceStartup < _nextAttemptAt)
            {
                yield return null;
            }

            var uri = _metricsLogger.BaseUri;
            var authorization = _metricsLogger.AuthorizationHeader;

            using (var request = new UnityWebRequest(uri, UnityWebRequest.kHttpVerbPOST))
            {
                request.uploadHandler = new UploadHandlerRaw(_heldBatch);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.timeout = 15;
                request.useHttpContinue = true;
                request.redirectLimit = 5;
                if (authorization != null)
                {
                    request.SetRequestHeader("Authorization", authorization);
                }

                _activeRequest = request;
                try
                {
                    yield return request.SendWebRequest();
                    ClassifyResult(request);
                }
                finally
                {
                    _activeRequest = null;
                }
            }

            switch (_lastOutcome)
            {
                case SendOutcome.Success:
                    _sentBatches++;
                    ReleaseHeldBatch();
                    OnEndpointReachable();
                    break;

                case SendOutcome.Rejected:
                    _droppedRejected += _heldBatchRecords;
                    ReleaseHeldBatch();
                    OnEndpointReachable();
                    break;

                case SendOutcome.Retryable:
                    OnRetryableFailure();
                    break;
            }
        }

        _isRunning = false;
    }

    private void TakeBatchFromBuffer()
    {
        var amountToTake = Mathf.Min(_sendBuffer.Count, BatchSize);
        for (var i = 0; i < amountToTake; i++)
        {
            _payloadBuilder.Append(_sendBuffer.Dequeue());
            _payloadBuilder.Append("\n");
        }

        // more GC friendly GetBytes implementation
        if (_payloadBuilder.Length > _charBuffer.Length)
        {
            _charBuffer = new char[_payloadBuilder.Length + 1024];
        }

        _payloadBuilder.CopyTo(0, _charBuffer, 0, _payloadBuilder.Length);
        _heldBatch = Encoding.UTF8.GetBytes(_charBuffer, 0, _payloadBuilder.Length);
        _heldBatchRecords = amountToTake;
        _payloadBuilder.Clear();
    }

    private void ReleaseHeldBatch()
    {
        _heldBatch = null;
        _heldBatchRecords = 0;
    }

    private void ClassifyResult(UnityWebRequest request)
    {
        switch (request.result)
        {
            case UnityWebRequest.Result.Success:
                _lastOutcome = SendOutcome.Success;
                return;

            case UnityWebRequest.Result.ProtocolError:
            {
                var code = request.responseCode;
                if (code >= 500 || code == 408 || code == 429)
                {
                    _lastOutcome = SendOutcome.Retryable;
                    _lastFailureReason = $"HTTP {code}";
                    return;
                }

                _lastOutcome = SendOutcome.Rejected;
                LogRejection(request, code);
                return;
            }

            default:
                // ConnectionError, DataProcessingError, or still InProgress after an abort.
                // Retrying is safe: InfluxDB writes of identical points are idempotent.
                _lastOutcome = SendOutcome.Retryable;
                _lastFailureReason = string.IsNullOrEmpty(request.error) ? request.result.ToString() : request.error;
                return;
        }
    }

    private void OnRetryableFailure()
    {
        _failedAttempts++;
        _consecutiveFailures++;

        var exponent = Mathf.Min(_consecutiveFailures - 1, 6); // 2^6 = 64 > cap
        var baseDelay = Mathf.Min(MaxBackoffSeconds, 1 << exponent);
        _currentBackoffSeconds = baseDelay;
        var delay = Mathf.Min(MaxBackoffSeconds, baseDelay * UnityEngine.Random.Range(1f - JitterFraction, 1f + JitterFraction));
        _nextAttemptAt = Time.realtimeSinceStartup + delay;

        if (_paused)
        {
            return;
        }

        if (_consecutiveFailures >= PauseAfterConsecutiveFailures)
        {
            _paused = true;
            _pausedSince = Time.realtimeSinceStartup;
            _droppedBufferFullAtPause = _droppedBufferFull;
            Debug.LogWarning($"[ServerMetrics]: InfluxDB unreachable ({_lastFailureReason}), pausing uploads; retrying every {baseDelay:0}s (backing off to {MaxBackoffSeconds:0}s)");
            return;
        }

        if (DebugLogging)
        {
            Debug.LogWarning($"[ServerMetrics]: Failed to submit a batch of metrics ({_lastFailureReason}), retrying in {delay:0.0}s");
        }
    }

    private void OnEndpointReachable()
    {
        if (_paused)
        {
            var duration = Time.realtimeSinceStartup - _pausedSince;
            var dropped = _droppedBufferFull - _droppedBufferFullAtPause;
            Debug.Log($"[ServerMetrics]: InfluxDB reachable again after {FormatDuration(duration)}; {dropped} records dropped while paused");
        }

        _paused = false;
        _consecutiveFailures = 0;
        _currentBackoffSeconds = 0f;
        _nextAttemptAt = 0f;
    }

    private void LogRejection(UnityWebRequest request, long code)
    {
        if (_throttleRejectionMessages)
        {
            _accumulatedRejections += 1;
            return;
        }

        Debug.LogError($"[ServerMetrics]: InfluxDB rejected a batch of {_heldBatchRecords} metric records with HTTP {code}; the batch was dropped");
        if (DebugLogging) Debug.LogError(request.downloadHandler?.text);
        InvokeHandler.Invoke(this, _notifySubsequentRejectionsAction, 5);
        _throttleRejectionMessages = true;
    }

    private void NotifySubsequentRejections()
    {
        _throttleRejectionMessages = false;
        if (_accumulatedRejections == 0) return;
        Debug.LogError($"[ServerMetrics]: {_accumulatedRejections} more batches were rejected by InfluxDB in the last 5 seconds");
        _accumulatedRejections = 0;
    }

    private static string FormatDuration(float seconds)
    {
        var span = TimeSpan.FromSeconds(seconds);
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m {span.Seconds}s";
        if (span.TotalMinutes >= 1) return $"{span.Minutes}m {span.Seconds}s";
        return $"{span.TotalSeconds:0.0}s";
    }

    void OnDestroy()
    {
        Stop();
    }

    /// <summary>
    /// Stops the upload loop and aborts any in-flight request. The held batch (if any) is kept and is
    /// sent first when <see cref="AddToSendBuffer"/> restarts the loop. Retry/pause state is reset so the
    /// restarted loop sends immediately. Counters are kept.
    /// </summary>
    public void Stop()
    {
        _isRunning = false;
        StopAllCoroutines();

        // A stopped coroutine never runs its finally/using blocks, so dispose the in-flight request here.
        if (_activeRequest != null)
        {
            var request = _activeRequest;
            _activeRequest = null;
            request.Abort();
            request.Dispose();
        }

        _paused = false;
        _consecutiveFailures = 0;
        _currentBackoffSeconds = 0f;
        _nextAttemptAt = 0f;
    }
}
