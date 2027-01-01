using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace TiaMcpServer.ModelContextProtocol
{
    /// <summary>Outcome of re-reading the Classic HMI tag tables after Delete() was invoked.</summary>
    public sealed class HmiTagTableDeleteVerdict
    {
        /// <summary>The target table name is no longer in the tag table list.</summary>
        public bool TargetAbsent { get; set; }
        /// <summary>Every other table that existed before the delete is still there.</summary>
        public bool AllOtherTablesKept { get; set; }
        /// <summary>Other tables that were present before the delete and are missing afterwards.</summary>
        public List<string> MissingOthers { get; } = new List<string>();
        public bool Ok => TargetAbsent && AllOtherTablesKept;
    }

    /// <summary>
    /// Decision logic behind DeleteHmiTagTable (Classic WinCC HMI tag tables).
    ///
    /// Zero dependency on Siemens.Engineering on purpose, like HmiDump/DeletePlcTagTable's helpers:
    /// the offline suite feeds it synthetic name lists and files. The rules kept here are the ones
    /// that decide whether something is allowed to be deleted and whether the result may be
    /// reported as success:
    ///  - the requested name must be ONE literal name (no wildcards, character classes or path
    ///    separators) and is matched exactly and case-sensitively; near misses are only suggestions,
    ///    never a reason to delete a different table;
    ///  - a backup is only accepted when the file exists, is non-empty, parses as XML and really
    ///    names the table that is about to be deleted;
    ///  - after Delete(), the target must be gone AND every other table that existed before must
    ///    still be listed; a partial result is never a success.
    /// </summary>
    internal static class HmiTagTableDelete
    {
        // Characters that turn a literal name into a pattern (or a path). Normal name characters
        // such as spaces, dots, hyphens, parentheses and CJK text are allowed.
        private static readonly char[] PatternOrPathChars = { '*', '?', '[', ']', '/', '\\' };

        // Characters that are invalid in a Windows file name. Listed explicitly because
        // Path.GetInvalidFileNameChars() is platform-specific: on Linux it only contains '/' and
        // '\0', while TIA Portal (and therefore backups) live on Windows. The offline suite runs
        // on both Windows and Linux, and the sanitized name must be the same on both.
        private static readonly char[] WindowsInvalidFileNameChars = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

        /// <summary>Returns a reason when the requested tag table name cannot be used for deletion, otherwise null.</summary>
        public static string? ValidateRequestedName(string? requested)
        {
            if (string.IsNullOrWhiteSpace(requested))
                return "tagTableName is empty. Pass one exact table name from GetHmiTagTables.";
            if (requested != requested!.Trim())
                return $"tagTableName '{requested}' has leading or trailing whitespace; pass the exact name from GetHmiTagTables.";
            if (requested.Length > 256)
                return "tagTableName is longer than 256 characters.";
            var bad = requested.IndexOfAny(PatternOrPathChars);
            if (bad >= 0)
                return $"tagTableName '{requested}' contains '{requested[bad]}'. Wildcards, character classes and path separators are not allowed; pass one exact table name from GetHmiTagTables.";
            foreach (var ch in requested)
                if (char.IsControl(ch))
                    return $"tagTableName '{requested}' contains a control character.";
            return null;
        }

        /// <summary>Exact (case-sensitive) match; null when no table carries exactly this name.</summary>
        public static string? FindExactName(IEnumerable<string> names, string requested)
        {
            foreach (var n in names)
                if (string.Equals(n, requested, StringComparison.Ordinal)) return n;
            return null;
        }

        /// <summary>Names that equal the requested one only when case is ignored. Suggestions only.</summary>
        public static List<string> CaseInsensitiveLookalikes(IEnumerable<string> names, string requested)
            => names.Where(n => !string.Equals(n, requested, StringComparison.Ordinal)
                                && string.Equals(n, requested, StringComparison.OrdinalIgnoreCase)).ToList();

        /// <summary>A single file name (no directory part) for the backup of one tag table.</summary>
        public static string BuildBackupFileName(string tableName, DateTime timestamp)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(tableName.Select(c =>
                invalid.Contains(c) || WindowsInvalidFileNameChars.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim();
            if (cleaned.Length == 0) cleaned = "table";
            if (cleaned.Length > 60) cleaned = cleaned.Substring(0, 60);
            return $"HmiTagTable_{cleaned}_{timestamp:yyyyMMdd_HHmmss_fff}.xml";
        }

        /// <summary>
        /// Checks that a backup file is usable BEFORE anything is deleted.
        /// Returns null when it is (bytes receives the file size), otherwise the reason it is not.
        /// </summary>
        public static string? ValidateBackupFile(string? path, string expectedTableName, out long bytes)
        {
            bytes = 0;
            if (string.IsNullOrWhiteSpace(path)) return "no backup path was produced.";
            FileInfo fi;
            try { fi = new FileInfo(path); }
            catch (Exception ex) { return "backup path is not a valid file path: " + ex.Message; }
            if (!fi.Exists) return "backup file does not exist: " + path;
            bytes = fi.Length;
            if (bytes <= 0) return "backup file is empty: " + path;

            XDocument doc;
            try { doc = XDocument.Load(fi.FullName); }
            catch (Exception ex) { return "backup file is not valid XML: " + ex.Message; }

            var tableElement = doc.Descendants()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "Hmi.Tag.TagTable", StringComparison.Ordinal)
                                     || string.Equals(e.Name.LocalName, "TagTable", StringComparison.Ordinal));
            if (tableElement == null) return "backup file does not contain an HMI tag table element.";
            var nameElement = tableElement.Descendants().FirstOrDefault(e => string.Equals(e.Name.LocalName, "Name", StringComparison.Ordinal));
            var got = nameElement?.Value?.Trim() ?? "";
            if (!string.Equals(got, expectedTableName, StringComparison.Ordinal))
                return $"backup file describes table '{got}', but the table about to be deleted is '{expectedTableName}'.";
            return null;
        }

        /// <summary>After Delete(): target gone and every other table kept. Names are compared exactly (Ordinal).</summary>
        public static HmiTagTableDeleteVerdict VerifyAfterDelete(IEnumerable<string> before, IEnumerable<string> after, string target)
        {
            var beforeList = before.ToList();
            var afterSet = new HashSet<string>(after, StringComparer.Ordinal);
            var verdict = new HmiTagTableDeleteVerdict
            {
                TargetAbsent = !afterSet.Contains(target)
            };
            foreach (var n in beforeList)
            {
                if (string.Equals(n, target, StringComparison.Ordinal)) continue;
                if (!afterSet.Contains(n)) verdict.MissingOthers.Add(n);
            }
            verdict.AllOtherTablesKept = verdict.MissingOthers.Count == 0;
            return verdict;
        }
    }
}
