namespace RobotCommand.Controls;

internal sealed class VideoFrameRateCounter
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);
    private readonly Queue<(long Sequence, DateTimeOffset Timestamp)> _samples = new();

    public double? FramesPerSecond { get; private set; }

    public double? Add(long sequence, DateTimeOffset timestamp)
    {
        if (_samples.TryPeek(out var latest) && sequence <= latest.Sequence)
        {
            return FramesPerSecond;
        }

        _samples.Enqueue((sequence, timestamp));
        while (_samples.Count > 2 && timestamp - _samples.Peek().Timestamp > Window)
        {
            _samples.Dequeue();
        }

        if (_samples.Count >= 2)
        {
            var first = _samples.Peek();
            var elapsed = (timestamp - first.Timestamp).TotalSeconds;
            if (elapsed > 0)
            {
                FramesPerSecond = (sequence - first.Sequence) / elapsed;
            }
        }

        return FramesPerSecond;
    }

    public void Reset()
    {
        _samples.Clear();
        FramesPerSecond = null;
    }
}
