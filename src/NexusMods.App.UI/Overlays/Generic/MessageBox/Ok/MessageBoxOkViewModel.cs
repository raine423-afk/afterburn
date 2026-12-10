using Microsoft.Extensions.DependencyInjection;
using NexusMods.App.UI.Controls.MarkdownRenderer;
using NexusMods.App.UI.Resources;
using R3;
using ReactiveUI.Fody.Helpers;

namespace NexusMods.App.UI.Overlays.Generic.MessageBox.Ok;

public class MessageBoxOkViewModel : AOverlayViewModel<IMessageBoxOkViewModel, Unit>, IMessageBoxOkViewModel
{
    [Reactive] public string Title { get; set; } = Language.CancelDownloadOverlayView_Title;

    [Reactive]
    public string Description { get; set; } = "This is some very long design only text that spans multiple lines!! This text is super cool!!";

    [Reactive] public required IMarkdownRendererViewModel? MarkdownRenderer { get; set; }
    
    /// <summary>
    /// Shows the 'Game is already Running' error when you try to synchronize and a game is already running (usually on Windows).
    /// </summary>
    public static Task ShowGameAlreadyRunningError(IServiceProvider serviceProvider, string gameName)
    {
        return Show(serviceProvider, Language.ErrorGameAlreadyRunning_Title, string.Format(Language.ErrorGameAlreadyRunning_Description, gameName));
    }

    /// <summary>
    /// Afterburn: a game tool (such as REDmod) failed. Shows what the tool itself said and what to try, instead of
    /// the "Unhandled Exception" crash window.
    /// </summary>
    public static Task ShowToolFailedError(IServiceProvider serviceProvider, NexusMods.Abstractions.Loadouts.Exceptions.ToolFailedException error, string gameName)
    {
        var code = error.ExitCode is { } c ? $" (exit code {c})" : string.Empty;
        var output = string.IsNullOrWhiteSpace(error.Output) ? "(it didn't print anything)" : error.Output.Replace("```", "``\u200B`");
        var markdown = $"**What {error.ToolName} said{code}:**\n\n```\n{output}\n```";
        return Show(serviceProvider,
            $"{error.ToolName} couldn't finish",
            error.Advice,
            markdown);
    }

    /// <summary>
    /// Afterburn: any other Apply failure, shown as a message rather than a crash window.
    /// </summary>
    public static Task ShowApplyFailedError(IServiceProvider serviceProvider, Exception error, string gameName)
    {
        var inner = error is AggregateException agg ? agg.Flatten().InnerExceptions.FirstOrDefault() ?? error : error;
        var text = inner.Message.Replace("```", "``\u200B`");
        if (text.Length > 3000) text = text[..3000] + "…";
        return Show(serviceProvider,
            "Apply couldn't finish",
            $"Afterburn couldn't finish applying your mods for {gameName}. Close the game if it's open and press Apply again. If it keeps happening, the details below say what went wrong.",
            $"**Error:**\n\n```\n{inner.GetType().Name}: {text}\n```");
    }

    public static async Task Show(IServiceProvider serviceProvider, string title, string description, string? markdown = null)
    {
        var overlayController = serviceProvider.GetRequiredService<IOverlayController>();
        
        IMarkdownRendererViewModel? markdownRenderer = null;
        if (markdown != null)
        {
            markdownRenderer = serviceProvider.GetRequiredService<IMarkdownRendererViewModel>();
            markdownRenderer.Contents = markdown;
        }
        
        var viewModel = new MessageBoxOkViewModel
        {
            Title = title,
            Description = description,
            MarkdownRenderer = markdownRenderer,
        };
        await overlayController.EnqueueAndWait(viewModel);
    }
}
