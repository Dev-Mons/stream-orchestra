namespace StreamOrchestra.App.Services;

/// <summary>플레이어가 보낸 8kHz 모노 소리 한 덩어리. MediaTimeSeconds는 첫 표본의 미디어 시간이다.</summary>
public sealed record SyncAudioChunk(
    long Sequence,
    double MediaTimeSeconds,
    double PlaybackRate,
    short[] Samples);

/// <summary>미디어 시간이 붙은 특징 프레임 묶음(시간순). Features는 프레임마다 BandCount개씩 이어 붙인다.</summary>
public sealed record SyncAudioFrames(double[] MediaTimesSeconds, float[] Features)
{
    public int Count => MediaTimesSeconds.Length;
}

public sealed record SyncAudioMatch(double LagMs, double Score, double SecondScore)
{
    public bool IsConfident =>
        Score >= SyncAudioCorrelator.MinimumScore &&
        Score - SecondScore >= SyncAudioCorrelator.MinimumPeakGap;
}

/// <summary>
/// 한 방송의 소리를 10ms마다 8개 대역의 로그 에너지로 바꿔 최근 45초를 보관한다.
/// 음량이 방송마다 달라도 비교되도록 값 자체가 아니라 시간에 따른 변화를 나중에 비교한다.
/// </summary>
public sealed class SyncAudioFeatureBuffer
{
    public const int SampleRate = 8000;
    public const int HopSamples = 80;
    public const int WindowSamples = 256;
    public const int BandCount = 8;
    public const double FrameMilliseconds = 1000d * HopSamples / SampleRate;
    private const int Capacity = 4500;
    private const double MaximumMediaTimeGapSeconds = 0.25;
    private const double EnergyFloor = 1e-9;

    private static readonly double[] BandEdgesHz = [200, 320, 500, 750, 1100, 1600, 2300, 3100, 3800];
    private static readonly float[] Hann = CreateHann();
    private static readonly (double Cos, double Sin)[] Twiddles = CreateTwiddles();

    private readonly float[] _window = new float[WindowSamples];
    private readonly double[] _real = new double[WindowSamples];
    private readonly double[] _imaginary = new double[WindowSamples];
    private readonly double[] _mediaTimes = new double[Capacity];
    private readonly float[] _features = new float[Capacity * BandCount];
    private int _windowPosition;
    private int _windowFilled;
    private int _samplesSinceFrame;
    private int _frameStart;
    private int _frameCount;
    private long? _lastSequence;
    private double? _nextMediaTime;

    public int FrameCount => _frameCount;

    public void Clear()
    {
        _frameStart = 0;
        _frameCount = 0;
        ResetWindow();
        _lastSequence = null;
        _nextMediaTime = null;
    }

    public void Add(SyncAudioChunk chunk)
    {
        if (chunk.Samples.Length == 0 || !double.IsFinite(chunk.MediaTimeSeconds))
        {
            return;
        }

        var rate = double.IsFinite(chunk.PlaybackRate) && chunk.PlaybackRate is > 0.25 and < 4
            ? chunk.PlaybackRate
            : 1;
        var isContinuous = _lastSequence is { } last && chunk.Sequence == last + 1 &&
                           _nextMediaTime is { } expected &&
                           Math.Abs(chunk.MediaTimeSeconds - expected) <= MaximumMediaTimeGapSeconds;
        if (!isContinuous)
        {
            // 탐색·끊김 뒤에는 이전 소리와 섞인 프레임을 만들지 않도록 창을 비운다.
            ResetWindow();
            if (_frameCount > 0 &&
                chunk.MediaTimeSeconds < _mediaTimes[(_frameStart + _frameCount - 1) % Capacity] - 5)
            {
                // 미디어 시간이 크게 되돌아갔다면 플레이어가 새로 시작한 것이라 예전 프레임은 못 쓴다.
                _frameStart = 0;
                _frameCount = 0;
            }
        }

        var secondsPerSample = rate / SampleRate;
        for (var index = 0; index < chunk.Samples.Length; index++)
        {
            _window[_windowPosition] = chunk.Samples[index] / 32768f;
            _windowPosition = (_windowPosition + 1) % WindowSamples;
            _windowFilled = Math.Min(WindowSamples, _windowFilled + 1);
            if (++_samplesSinceFrame < HopSamples || _windowFilled < WindowSamples)
            {
                continue;
            }

            _samplesSinceFrame = 0;
            var newestSampleTime = chunk.MediaTimeSeconds + index * secondsPerSample;
            EmitFrame(newestSampleTime - WindowSamples / 2 * secondsPerSample);
        }

        _lastSequence = chunk.Sequence;
        _nextMediaTime = chunk.MediaTimeSeconds + chunk.Samples.Length * secondsPerSample;
    }

    public SyncAudioFrames Snapshot()
    {
        var times = new double[_frameCount];
        var features = new float[_frameCount * BandCount];
        for (var index = 0; index < _frameCount; index++)
        {
            var source = (_frameStart + index) % Capacity;
            times[index] = _mediaTimes[source];
            Array.Copy(_features, source * BandCount, features, index * BandCount, BandCount);
        }

        return new SyncAudioFrames(times, features);
    }

    private void ResetWindow()
    {
        _windowPosition = 0;
        _windowFilled = 0;
        _samplesSinceFrame = 0;
    }

    private void EmitFrame(double mediaTimeSeconds)
    {
        for (var index = 0; index < WindowSamples; index++)
        {
            _real[index] = _window[(_windowPosition + index) % WindowSamples] * Hann[index];
            _imaginary[index] = 0;
        }

        Transform(_real, _imaginary);
        var slot = (_frameStart + _frameCount) % Capacity;
        if (_frameCount == Capacity)
        {
            _frameStart = (_frameStart + 1) % Capacity;
        }
        else
        {
            _frameCount++;
        }

        _mediaTimes[slot] = mediaTimeSeconds;
        var binHz = (double)SampleRate / WindowSamples;
        for (var band = 0; band < BandCount; band++)
        {
            var from = (int)Math.Ceiling(BandEdgesHz[band] / binHz);
            var to = (int)Math.Ceiling(BandEdgesHz[band + 1] / binHz);
            var energy = 0d;
            for (var bin = from; bin < to; bin++)
            {
                energy += _real[bin] * _real[bin] + _imaginary[bin] * _imaginary[bin];
            }

            _features[slot * BandCount + band] = (float)Math.Log(energy / (to - from) + EnergyFloor);
        }
    }

    private static void Transform(double[] real, double[] imaginary)
    {
        var length = real.Length;
        for (int index = 1, reversed = 0; index < length; index++)
        {
            var bit = length >> 1;
            for (; (reversed & bit) != 0; bit >>= 1)
            {
                reversed ^= bit;
            }

            reversed ^= bit;
            if (index < reversed)
            {
                (real[index], real[reversed]) = (real[reversed], real[index]);
                (imaginary[index], imaginary[reversed]) = (imaginary[reversed], imaginary[index]);
            }
        }

        for (var size = 2; size <= length; size <<= 1)
        {
            var step = length / size;
            for (var start = 0; start < length; start += size)
            {
                for (var offset = 0; offset < size / 2; offset++)
                {
                    var (cos, sin) = Twiddles[offset * step];
                    var even = start + offset;
                    var odd = even + size / 2;
                    var oddReal = real[odd] * cos + imaginary[odd] * sin;
                    var oddImaginary = imaginary[odd] * cos - real[odd] * sin;
                    real[odd] = real[even] - oddReal;
                    imaginary[odd] = imaginary[even] - oddImaginary;
                    real[even] += oddReal;
                    imaginary[even] += oddImaginary;
                }
            }
        }
    }

    private static float[] CreateHann() => Enumerable.Range(0, WindowSamples)
        .Select(index => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * index / (WindowSamples - 1))))
        .ToArray();

    private static (double Cos, double Sin)[] CreateTwiddles() => Enumerable.Range(0, WindowSamples / 2)
        .Select(index => (Math.Cos(2 * Math.PI * index / WindowSamples), Math.Sin(2 * Math.PI * index / WindowSamples)))
        .ToArray();
}

/// <summary>두 방송의 특징을 공통 시계 위에 놓고, 같은 소리가 얼마나 어긋나 있는지 찾는다.</summary>
public static class SyncAudioCorrelator
{
    public const double MinimumScore = 0.25;
    public const double MinimumPeakGap = 0.07;
    private const double GridMs = SyncAudioFeatureBuffer.FrameMilliseconds;
    private const int Bands = SyncAudioFeatureBuffer.BandCount;
    private const int PeakExclusionFrames = 15;
    private const double MinimumCoverage = 0.7;
    private const double MinimumSearchRangeMs = 300;

    /// <summary>
    /// 반환하는 LagMs는 "같은 소리에 대해 other의 시계가 reference보다 얼마나 큰 값을 가리키는가"이다.
    /// 시계는 미디어 시간 × 1000 + 각자의 오프셋으로 만든다.
    /// </summary>
    public static SyncAudioMatch? Match(
        SyncAudioFrames reference,
        double referenceOffsetMs,
        SyncAudioFrames other,
        double otherOffsetMs,
        double centerLagMs,
        double searchRangeMs,
        double windowSeconds = 8)
    {
        if (reference.Count < 2 || other.Count < 2)
        {
            return null;
        }

        // 두 오프셋이 1e12 규모라 격자 번호는 reference 첫 프레임을 원점으로 잡아 작게 만든다.
        // 각 방송은 자기 첫 프레임을 기준으로 격자에 놓는다. 공통 격자에 바로 반올림하면 시차가
        // 격자 반 칸에 걸릴 때 프레임이 겹치거나 비어서 비교할 칸이 사라진다. 남는 소수 칸은 끝에 더한다.
        var originMs = reference.MediaTimesSeconds[0] * 1000 + referenceOffsetMs;
        var otherStartFrames = (other.MediaTimesSeconds[0] * 1000 + otherOffsetMs - originMs) / GridMs;
        var otherStart = (int)Math.Round(otherStartFrames);
        var residualMs = (otherStartFrames - otherStart) * GridMs;
        var referenceGrid = BuildGrid(reference, 0);
        var otherGrid = BuildGrid(other, otherStart);
        var window = (int)Math.Round(windowSeconds * 1000 / GridMs);
        var center = (int)Math.Round(centerLagMs / GridMs);

        // 가진 소리 길이로 감당할 수 있는 만큼만 찾는다. 처음에는 좁게, 쌓일수록 넓게.
        var affordable = (referenceGrid.Length - window) / 2 - 2;
        var range = Math.Min((int)Math.Round(searchRangeMs / GridMs), affordable);
        if (range * GridMs < MinimumSearchRangeMs)
        {
            return null;
        }

        var windowEnd = Math.Min(otherGrid.End, referenceGrid.End + center - range);
        var windowStart = windowEnd - window;
        if (windowStart < otherGrid.Start || windowStart - center - range < referenceGrid.Start)
        {
            return null;
        }

        var scores = new double[2 * range + 1];
        var best = -1;
        for (var step = 0; step < scores.Length; step++)
        {
            scores[step] = Score(otherGrid, referenceGrid, windowStart, window, center - range + step);
            if (best < 0 || scores[step] > scores[best])
            {
                best = step;
            }
        }

        // 봉우리가 탐색 범위 끝에 걸리면 진짜 봉우리는 범위 밖에 있을 수 있다.
        if (best <= 0 || best >= scores.Length - 1 || scores[best] <= 0)
        {
            return null;
        }

        var second = 0d;
        for (var step = 0; step < scores.Length; step++)
        {
            if (Math.Abs(step - best) > PeakExclusionFrames)
            {
                second = Math.Max(second, scores[step]);
            }
        }

        var curvature = scores[best - 1] - 2 * scores[best] + scores[best + 1];
        var fraction = curvature < 0 ? 0.5 * (scores[best - 1] - scores[best + 1]) / curvature : 0;
        var lagFrames = center - range + best + Math.Clamp(fraction, -0.5, 0.5);
        return new SyncAudioMatch(lagFrames * GridMs + residualMs, scores[best], second);
    }

    private static double Score(Grid other, Grid reference, int windowStart, int window, int lag)
    {
        double cross = 0, otherPower = 0, referencePower = 0;
        var used = 0;
        for (var index = windowStart; index < windowStart + window; index++)
        {
            var otherSlot = index - other.Start;
            var referenceSlot = index - lag - reference.Start;
            if (!other.Valid[otherSlot] || !reference.Valid[referenceSlot])
            {
                continue;
            }

            used++;
            var otherBase = otherSlot * Bands;
            var referenceBase = referenceSlot * Bands;
            for (var band = 0; band < Bands; band++)
            {
                var x = other.Deltas[otherBase + band];
                var r = reference.Deltas[referenceBase + band];
                cross += x * r;
                otherPower += x * x;
                referencePower += r * r;
            }
        }

        // 무음이면 변화량이 전부 0이라 비교할 것이 없다.
        if (used < window * MinimumCoverage || otherPower < 1e-3 * used || referencePower < 1e-3 * used)
        {
            return 0;
        }

        return cross / Math.Sqrt(otherPower * referencePower);
    }

    private static Grid BuildGrid(SyncAudioFrames frames, int first)
    {
        var startSeconds = frames.MediaTimesSeconds[0];
        int SlotOf(double mediaTime) => (int)Math.Round((mediaTime - startSeconds) * 1000 / GridMs);
        var length = Math.Max(0, SlotOf(frames.MediaTimesSeconds[^1]) + 1);
        var levels = new float[length * Bands];
        var present = new bool[length];
        for (var index = 0; index < frames.Count; index++)
        {
            var slot = SlotOf(frames.MediaTimesSeconds[index]);
            if (slot < 0 || slot >= length)
            {
                continue;
            }

            Array.Copy(frames.Features, index * Bands, levels, slot * Bands, Bands);
            present[slot] = true;
        }

        var deltas = new float[length * Bands];
        var valid = new bool[length];
        for (var slot = 1; slot < length; slot++)
        {
            if (!present[slot] || !present[slot - 1])
            {
                continue;
            }

            valid[slot] = true;
            for (var band = 0; band < Bands; band++)
            {
                deltas[slot * Bands + band] = levels[slot * Bands + band] - levels[(slot - 1) * Bands + band];
            }
        }

        return new Grid(first, deltas, valid);
    }

    private sealed record Grid(int Start, float[] Deltas, bool[] Valid)
    {
        public int Length => Valid.Length;

        public int End => Start + Valid.Length;
    }
}

/// <summary>
/// 측정값 하나로 움직이지 않고, 연속 세 번이 40ms 안에서 일치할 때만 보정값으로 받아들인다.
/// 한 번 잡은 값은 소리가 끊겨도 유지한다. 두 방송의 송출 지연 차이는 금방 변하지 않기 때문이다.
/// </summary>
public sealed class SyncAudioOffsetTracker
{
    public const double AgreementMs = 40;
    public const double FullSearchRangeMs = 12000;
    public const double LockedSearchRangeMs = 1500;
    private static readonly TimeSpan MeasurementLifetime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LockHold = TimeSpan.FromSeconds(15);
    private readonly List<(DateTimeOffset At, double OffsetMs)> _recent = [];

    /// <summary>이 방송의 시계에 더해야 기준 방송과 같은 소리가 같은 값을 가리키게 되는 보정(ms).</summary>
    public double? OffsetMs { get; private set; }

    public DateTimeOffset? LastConfirmedAtUtc { get; private set; }

    public bool IsTracking(DateTimeOffset now) =>
        LastConfirmedAtUtc is { } confirmed && now - confirmed <= LockHold;

    public double SearchCenterLagMs => -(OffsetMs ?? 0);

    public double SearchRangeMs(DateTimeOffset now) => IsTracking(now) ? LockedSearchRangeMs : FullSearchRangeMs;

    public void Reset()
    {
        _recent.Clear();
        OffsetMs = null;
        LastConfirmedAtUtc = null;
    }

    /// <summary>적용 중인 보정값은 두고, 아직 확정 전인 측정만 버린다.</summary>
    public void ClearPending()
    {
        _recent.Clear();
        LastConfirmedAtUtc = null;
    }

    public void Add(SyncAudioMatch? match, DateTimeOffset now)
    {
        _recent.RemoveAll(item => now - item.At > MeasurementLifetime);
        if (match is not { IsConfident: true })
        {
            return;
        }

        _recent.Add((now, -match.LagMs));
        if (_recent.Count < 3)
        {
            return;
        }

        var latest = _recent.Skip(_recent.Count - 3).Select(item => item.OffsetMs).Order().ToArray();
        if (latest[2] - latest[0] > AgreementMs)
        {
            return;
        }

        var agreed = latest[1];
        OffsetMs = OffsetMs is { } current && Math.Abs(agreed - current) <= AgreementMs
            ? current + (agreed - current) * 0.3
            : agreed;
        LastConfirmedAtUtc = now;
    }
}
