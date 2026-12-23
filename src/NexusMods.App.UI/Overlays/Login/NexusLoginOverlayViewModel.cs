using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Sdk.Jobs;
using R3;
using ReactiveUI.Fody.Helpers;

namespace NexusMods.App.UI.Overlays.Login;

public class NexusLoginOverlayViewModel : AOverlayViewModel<INexusLoginOverlayViewModel>, INexusLoginOverlayViewModel
{
    public NexusLoginOverlayViewModel(IJob job, IJobMonitor jobMonitor, ILoginManager loginManager)
    {
        if (job.Definition is IOAuthJob oAuthJob)
        {
            oAuthJob.LoginUriSubject
                .ObserveOnUIThreadDispatcher()
                .Subscribe(this, static (uri, self) => self.Uri = uri);
        }

        Cancel = new ReactiveCommand(execute: _ =>
        {
            // Afterburn: actually stop the sign-in. The job stops waiting for the browser (and any token exchange in
            // progress), and the login manager discards anything that still arrives for this attempt.
            jobMonitor.Cancel(job.Id);
            loginManager.CancelLogin();
            Close();
        });
    }

    public ReactiveCommand Cancel { get; }
    [Reactive] public Uri? Uri { get; private set; }
}
