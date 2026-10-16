namespace Jarvis.Voice;

/// <summary>
/// A small, local voice activity detector over frame energy. It tracks the noise floor while nothing is said, starts speech after a few
/// loud frames in a row, ends it after a stretch of quiet, drops anything too short to be speech, and cuts an utterance that runs too
/// long. It does no inference and allocates only the segment it returns. The segment holds a little audio from before the start, so
/// the first syllable is not lost, and the buffer is cleared as soon as the segment is handed over.
/// </summary>
public sealed class EnergyVad(VoiceLimits? limits = null) : IVadProvider
{
    private const double MinimumThreshold = 0.006;
    private const double NoiseSmoothing = 0.02;
    private const int CalibrationFrames = 8;
    private const double CalibrationCap = 0.05;

    private readonly VoiceLimits _limits = limits ?? new VoiceLimits();
    private readonly Queue<byte[]> _preRoll = new();
    private readonly List<byte[]> _speech = [];
    private double _noise = 0.002;
    private double _factor = 3.0;
    private int _loudRun;
    private int _quietRun;
    private int _speechFrames;
    private int _voicedFrames;
    private int _calibration = CalibrationFrames;
    private bool _inSpeech;

    public ComponentHealth Health => ComponentHealth.Ready;

    /// <summary>The level a frame must exceed to be speech right now (before any playback gate).</summary>
    public double Threshold => Math.Max(MinimumThreshold, _noise * _factor);

    public void Configure(double sensitivity)
    {
        // 0 = hard of hearing (factor 6), 1 = very sensitive (factor 1.8).
        var s = Math.Clamp(sensitivity, 0, 1);
        _factor = 6.0 - s * 4.2;
    }

    public void Reset()
    {
        foreach (var frame in _speech)
        {
            Array.Clear(frame);
        }

        foreach (var frame in _preRoll)
        {
            Array.Clear(frame);
        }

        _speech.Clear();
        _preRoll.Clear();
        _loudRun = 0;
        _quietRun = 0;
        _speechFrames = 0;
        _voicedFrames = 0;
        _inSpeech = false;
    }

    public VadResult Process(ReadOnlySpan<byte> frame, double gate)
    {
        var level = VoiceAudio.Rms(frame);
        var threshold = Math.Max(Threshold, gate);
        var loud = level >= threshold;
        var copy = frame.ToArray();

        if (!_inSpeech)
        {
            if (_calibration > 0 && level < CalibrationCap)
            {
                // The first frames after start-up: the room is learned fast (never from something as loud as speech).
                _calibration--;
                _noise += 0.3 * (level - _noise);
                _loudRun = 0;
                _preRoll.Enqueue(copy);
                while (_preRoll.Count > _limits.PreRollFrames + _limits.StartFrames)
                {
                    Array.Clear(_preRoll.Dequeue());
                }

                return new VadResult(VadEvent.None, level, false);
            }

            if (!loud)
            {
                // The floor follows the room only while nobody is speaking, and never while JARVIS plays (a gate is set): its own echo
                // is not the room, and learning it would leave the owner unheard for seconds afterwards.
                if (gate <= 0)
                {
                    _noise += NoiseSmoothing * (level - _noise);
                }

                _loudRun = 0;
            }
            else
            {
                _loudRun++;
            }

            _preRoll.Enqueue(copy);
            while (_preRoll.Count > _limits.PreRollFrames + _limits.StartFrames)
            {
                Array.Clear(_preRoll.Dequeue());
            }

            if (_loudRun >= _limits.StartFrames)
            {
                _inSpeech = true;
                _quietRun = 0;
                _speechFrames = _preRoll.Count;
                _voicedFrames = _loudRun;
                _speech.AddRange(_preRoll);
                _preRoll.Clear();
                return new VadResult(VadEvent.SpeechStart, level, true);
            }

            return new VadResult(VadEvent.None, level, false);
        }

        _speech.Add(copy);
        _speechFrames++;
        _voicedFrames += loud ? 1 : 0;
        _quietRun = loud ? 0 : _quietRun + 1;
        var tooLong = _speechFrames >= _limits.MaxUtteranceFrames;
        if (_quietRun >= _limits.SilenceFrames || tooLong)
        {
            var voiced = _voicedFrames;
            var frames = _speechFrames;
            var segment = Join();
            Reset();
            return voiced < _limits.MinSpeechFrames && !tooLong
                ? new VadResult(VadEvent.Discarded, level, false, null, false, frames)
                : new VadResult(VadEvent.SpeechEnd, level, false, segment, tooLong, frames);
        }

        return new VadResult(VadEvent.None, level, true);
    }

    private byte[] Join()
    {
        var total = 0;
        foreach (var part in _speech)
        {
            total += part.Length;
        }

        var all = new byte[total];
        var offset = 0;
        foreach (var part in _speech)
        {
            Buffer.BlockCopy(part, 0, all, offset, part.Length);
            offset += part.Length;
        }

        return all;
    }
}