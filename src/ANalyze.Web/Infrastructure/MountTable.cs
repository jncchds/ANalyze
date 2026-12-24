using System.Text.RegularExpressions;

namespace ANalyze.Web.Infrastructure;

/// <summary>Which disk each mount point is on (Linux). A container sees one disk as many mounts, all with that disk's free space.</summary>
public static partial class MountTable
{
    public static Dictionary<string, string> Read()
    {
        try
        {
            return Parse(File.ReadLines("/proc/self/mountinfo"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Mount point → disk: the ZFS pool, the device or share, or else the device number.</summary>
    public static Dictionary<string, string> Parse(IEnumerable<string> lines)
    {
        var disks = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            // id parent major:minor root mount-point options [optional fields] - type source super-options
            var halves = line.Split(" - ", 2);
            var (left, right) = (halves[0].Split(' '), halves.Length == 2 ? halves[1].Split(' ') : []);
            if (left.Length < 5 || right.Length < 2)
            {
                continue;
            }

            var (type, source) = (right[0], Unescape(right[1]));
            disks[Unescape(left[4])] = type == "zfs" ? "zfs:" + source.Split('/')[0]
                : source.StartsWith('/') ? source
                : left[2];
        }

        return disks;
    }

    private static string Unescape(string s) => Octal().Replace(s, m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex Octal();
}
