using System.Text.Json.Serialization;

namespace Kintsugi.Domain.Enums;

/// <summary>
/// What a host is for, as its own agent detects it on every check-in (<c>RegisterHostRequest.isServer</c>, IP-1128). The
/// Windows agent asks <c>ProductType</c> (anything but a workstation is a server); the Linux agent asks
/// whether the default target is <c>graphical.target</c> <em>and</em> <c>display-manager.service</c> is loaded (both is an
/// end-user device, anything else a server). macOS never sends it, so a Mac stays an end-user device. Neither agent patches
/// a server by itself: the tray's prompted cycle, the silent pass and Linux's unattended cycle all stand down there, and
/// only an administrator's forced run or the server patch run the server orders (IP-1131) patches it.
/// </summary>
/// <remarks>
/// Stored and sent to the admin UI by <b>name</b>, so a value can be added but never renamed. Detected rather than set
/// by an administrator on purpose (IP-1127): an override waits until a real server is detected wrong.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HostRole
{
    /// <summary>A laptop or desktop somebody works at. Every host is one until its agent says otherwise.</summary>
    EndUserDevice,

    /// <summary>A Windows Server, or a Linux host that boots to no graphical session.</summary>
    Server,
}
