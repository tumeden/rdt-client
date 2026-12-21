using System.Globalization;

namespace RdtClient.Service.Services.DebridClients;

/// <summary>Provider job identity, separate from both the provider content hash and the public local NZB hash.</summary>
public static class TorBoxUsenetIdentity
{
    private const String Prefix = "torbox:usenet:";
    private const String QueuedPrefix = Prefix + "queued:";

    public static String Active(Int64 id) => Prefix + id.ToString(CultureInfo.InvariantCulture);
    public static String Queued(String hash) => QueuedPrefix + hash.ToLowerInvariant();

    public static Boolean TryGetId(String? reference, out Int64 id)
    {
        id = 0;
        return reference != null && reference.StartsWith(Prefix, StringComparison.Ordinal)
               && Int64.TryParse(reference[Prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out id)
               && id > 0 && reference == Active(id);
    }

    public static String? GetQueuedHash(String? reference) =>
        reference != null && reference.StartsWith(QueuedPrefix, StringComparison.Ordinal) ? reference[QueuedPrefix.Length..] : null;

    public static Boolean IsReference(String? reference) => reference?.StartsWith(Prefix, StringComparison.Ordinal) == true;
}
