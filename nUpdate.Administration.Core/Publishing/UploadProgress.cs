using nUpdate.Administration.TransferInterface;

namespace nUpdate.Administration.Core.Publishing;

/// <summary>
///     Turns the bytes of several uploads into the percentage of the pipeline step that uploads them: whole percents
///     only and never backwards, because FTP and SFTP report through <see cref="Progress{T}" />, which can deliver late
///     and out of order.
/// </summary>
internal sealed class UploadProgress(IProgress<double> step, long totalBytes)
{
    private readonly Lock _lock = new();
    private int _file;
    private long _finished;
    private int _reported = -1;

    /// <summary>The progress to pass to the upload of the next file; it falls silent once the file is finished.</summary>
    public IProgress<TransferProgress> Next()
    {
        int file;
        lock (_lock)
            file = _file;
        return new Reporter<TransferProgress>(p =>
        {
            lock (_lock)
            {
                if (file == _file)
                    Report(_finished + p.BytesTransferred);
            }
        });
    }

    /// <summary>Records a finished file of the given size.</summary>
    public void Finished(long bytes)
    {
        lock (_lock)
        {
            _file++;
            _finished += bytes;
            Report(_finished);
        }
    }

    private void Report(long bytes)
    {
        var percentage = totalBytes <= 0 ? 100 : (int)Math.Min(100, 100 * bytes / totalBytes);
        if (percentage <= _reported)
            return;
        _reported = percentage;
        step.Report(percentage);
    }
}
