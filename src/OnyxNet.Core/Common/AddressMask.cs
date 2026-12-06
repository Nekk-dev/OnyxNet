namespace OnyxNet.Core.Common;

/// <summary>Hides the host part of an address for screenshots and screen sharing (Privacy Mode). Display only: stored data is not changed.</summary>
public static class AddressMask
{
    public static string Mask(string address)
    {
        if (string.IsNullOrEmpty(address)) return address;
        if (address.Contains(':'))
        {
            var parts = address.Split(':', StringSplitOptions.None);
            return parts.Length >= 2 ? $"{parts[0]}:{parts[1]}:••••" : address;
        }
        var octets = address.Split('.');
        return octets.Length == 4 ? $"{octets[0]}.{octets[1]}.•.•" : address;
    }
}
