using System.Reactive.Subjects;
using NexusMods.Abstractions.Logging;
using NLog;
using NLog.Targets;

namespace NexusMods.App;

public class ObservableLoggingTarget : Target, IObservableExceptionSource
{
    public IObservable<LogMessage> Exceptions => _exceptions;
    
    private Subject<LogMessage> _exceptions = new();
    
    protected override void Write(LogEventInfo logEvent)
    {
        if (logEvent.Level == LogLevel.Error || logEvent.Level == LogLevel.Fatal)
            // Afterburn: shown in the app and can be copied into reports, so redacted like the log file.
            _exceptions.OnNext(new LogMessage(logEvent.Exception, NexusMods.Sdk.LogRedactor.Redact(logEvent.FormattedMessage)));
    }
}
