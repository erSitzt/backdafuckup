using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace Backdafuckup.Agent.Core;

/// <summary>
/// Replication state read over LDAP: the constructed attributes msDS-NCReplCursors, msDS-NCReplInboundNeighbors,
/// msDS-ReplAttributeMetaData and msDS-ReplValueMetaData, whose values are XML ([MS-ADTS] 3.1.1.4.5).
/// </summary>
internal static class AdReplication
{
    public const string AttributeMetaData = "msDS-ReplAttributeMetaData";
    public const string ValueMetaData = "msDS-ReplValueMetaData";
    private const string Cursors = "msDS-NCReplCursors";
    private const string Neighbors = "msDS-NCReplInboundNeighbors";

    /// <summary>A replication partner this DC pulls a partition from.</summary>
    public sealed class Neighbor
    {
        public string Partition { get; set; } = string.Empty;

        /// <summary>The partner's server name (from the DN of its NTDS Settings).</summary>
        public string Source { get; set; } = string.Empty;

        public Guid SourceId { get; set; }

        /// <summary>The Win32 result of the last attempt; 0: it worked.</summary>
        public long LastResult { get; set; }

        public DateTime? LastSuccessUtc { get; set; }
    }

    /// <summary>The version and origin of an attribute or link value.</summary>
    public sealed class Change
    {
        /// <summary>The attribute's LDAP name.</summary>
        public string Attribute { get; set; } = string.Empty;

        public long Version { get; set; }

        public Guid Origin { get; set; }

        public long OriginUsn { get; set; }
    }

    /// <summary>The inbound partners of a partition; null: the DC does not hold it.</summary>
    public static List<Neighbor>? Inbound(IAdDirectory directory, string partition) =>
        Values(directory, partition, Neighbors)?.Select(x => new Neighbor
        {
            Partition = partition,
            Source = AdText.RdnValue(AdText.Parent(Text(x, "pszSourceDsaDN")) ?? Text(x, "pszSourceDsaDN")),
            SourceId = Id(x, "uuidSourceDsaObjGuid"),
            LastResult = Number(x, "dwLastSyncResult"),
            LastSuccessUtc = Time(x, "ftimeLastSyncSuccess"),
        }).ToList();

    /// <summary>Up to which USN of <paramref name="invocation"/> the DC has everything of the partition; null: it does not hold the partition or knows nothing of it.</summary>
    public static long? KnownUsn(IAdDirectory directory, string partition, Guid invocation) =>
        Values(directory, partition, Cursors)?.Where(x => Id(x, "uuidSourceDsaInvocationID") == invocation).Select(x => (long?)Number(x, "usnAttributeFilter")).Max();

    public static List<Change> Changes(AdRecord record) =>
        new[] { AttributeMetaData, ValueMetaData }.SelectMany(name => Parse(record, name)).Select(x => new Change
        {
            Attribute = x.Element("pszAttributeName")?.Value ?? string.Empty,
            Version = Number(x, "dwVersion"),
            Origin = Id(x, "uuidLastOriginatingDsaInvocationID"),
            OriginUsn = Number(x, "usnOriginatingChange"),
        }).ToList();

    private static List<XElement>? Values(IAdDirectory directory, string partition, string name)
    {
        try
        {
            var record = directory.Search(partition, "(objectClass=*)", AdScope.Base, new[] { name }, 1, null, fullValues: true).Records.FirstOrDefault();
            return record is null ? null : Parse(record, name);
        }
        catch (AdDirectoryException ex) when (ex.ResultCode is 32 or 10)
        {
            // noSuchObject, or a referral to a DC that holds the partition.
            return null;
        }
    }

    private static List<XElement> Parse(AdRecord record, string name)
    {
        var parsed = new List<XElement>();
        foreach (var value in record.Values(name))
        {
            // Terminated with a NUL.
            var text = (value as string ?? System.Text.Encoding.UTF8.GetString((byte[])value)).TrimEnd('\0', '\n', '\r', ' ');
            if (text.Length == 0)
            {
                continue;
            }

            try
            {
                parsed.Add(XElement.Parse(text));
            }
            catch (XmlException ex)
            {
                throw new AdDirectoryException($"{name} of {record.Dn} cannot be read: {ex.Message}", 0, ex);
            }
        }

        return parsed;
    }

    private static string Text(XElement x, string name) => x.Element(name)?.Value.Trim() ?? string.Empty;

    private static long Number(XElement x, string name) => long.TryParse(Text(x, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static Guid Id(XElement x, string name) => Guid.TryParse(Text(x, name), out var id) ? id : Guid.Empty;

    private static DateTime? Time(XElement x, string name) =>
        DateTime.TryParse(Text(x, name), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) && t.Year > 1601 ? t : (DateTime?)null;
}
