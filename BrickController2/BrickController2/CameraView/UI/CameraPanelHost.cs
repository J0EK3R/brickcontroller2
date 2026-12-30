// The single hook through which every page gets its camera panel.
using System;
using BrickController2.UI.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui;
using Microsoft.Maui.Controls;

namespace BrickController2.CameraView.UI;

/// <summary>
/// Wraps the content of a page in a <see cref="CameraPanelLayout"/> that holds the original content next to the
/// camera panel. <c>PageBase.AfterInitialize</c> calls <see cref="Attach"/> once per page; no page needs an edit.
/// </summary>
public static class CameraPanelHost
{
    /// <summary>
    /// Adds the panel to the page unless the panel is switched off (then the page is not touched at all). Never throws: if anything goes wrong the page stays as it was, the panel is
    /// a convenience and must not be able to break a page.
    /// </summary>
    /// <param name="page">A page whose <c>Content</c> is already set and whose binding context is the view model.</param>
    public static void Attach(ContentPage page)
    {
        try
        {
            var services = IPlatformApplication.Current?.Services.GetService<CameraPanelServices>();
            if (services is null || !services.Store.Enabled || page.Content is not { } original)
            {
                return;
            }

            // A page that shows a creation remembers its camera choice per creation.
            var layout = new CameraPanelLayout(services, page, () => (page.BindingContext as PlayerPageViewModel)?.Creation.Id);
            page.Content = null;
            layout.SetContent(original);
            page.Content = layout;
        }
        catch (Exception ex)
        {
            // Only the type: messages are not needed to find the cause and may contain camera addresses.
            Console.WriteLine("CameraPanel attach failed: " + ex.GetType().Name);
        }
    }
}
