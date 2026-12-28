using IPop.Web.Services;

namespace IPop.Web.Pages;

/// "Video call" next to Call in a DM (header, phone Info): shown only while 1:1 video is switched on
/// (CallState.VideoFeature). The same call as Call, with the camera turned on once it connects.
public partial class Chat
{
    private async Task StartVideoCallWith(Guid? userId)
    {
        if (userId is not { } id || id == Guid.Empty)
        {
            Toasts.Show("Could not start call: the contact is missing.", ToastKind.Error);
            return;
        }
        if (await CallStateSvc.CreateVideoAsync(id.ToString("D")) is null)
        {
            Toasts.Show(!string.IsNullOrWhiteSpace(CallStateSvc.LastError)
                ? CallStateSvc.LastError
                : "Could not start call. Make sure the contact is registered and active.", ToastKind.Error);
        }
    }
}
