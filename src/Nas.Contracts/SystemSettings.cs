namespace Nas.Contracts;

/// <summary>Clock of the server: time zone, NTP synchronisation and the current local date and time.</summary>
/// <param name="TimeZone">IANA name of the zone in use, for example <c>America/Toronto</c>.</param>
/// <param name="TimeZones">Every zone the server knows, sorted.</param>
/// <param name="NtpAvailable">The server has a time synchronisation service that can be switched on and off.</param>
/// <param name="NtpEnabled">The clock is kept in step with Internet time servers.</param>
/// <param name="NtpSynchronized">The clock has actually been synchronised.</param>
/// <param name="NtpServer">Servers chosen by the administrator, separated by spaces; empty when the system defaults are used.</param>
/// <param name="LocalTime">Current date and time in <paramref name="TimeZone"/>.</param>
public sealed record TimeStatus(string TimeZone, IReadOnlyList<string> TimeZones, bool NtpAvailable, bool NtpEnabled, bool NtpSynchronized,
    string NtpServer, DateTime LocalTime);

/// <param name="NtpServer">Servers separated by spaces; empty restores the system defaults.</param>
/// <param name="LocalTime">New local date and time. Only allowed (and required to be set) when NTP is disabled; ignored otherwise.</param>
public sealed record SetTimeRequest(string TimeZone, bool NtpEnabled, string NtpServer, DateTime? LocalTime);

/// <summary>Remote shell access (the SSH server) of the machine.</summary>
/// <param name="Installed">An SSH server is installed.</param>
/// <param name="Enabled">The SSH server starts with the machine.</param>
/// <param name="Active">The SSH server is running now.</param>
public sealed record SshStatus(bool Installed, bool Enabled, bool Active);

public sealed record SetSshRequest(bool Enabled);
