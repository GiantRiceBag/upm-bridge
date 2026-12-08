using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace UpmBridge.Editor
{
    internal sealed class PackageVersion : IComparer<string>
    {
        internal static readonly IComparer<string> Comparer = new PackageVersion();

        private static readonly Regex Pattern = new Regex(
            @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
            RegexOptions.CultureInvariant);

        int IComparer<string>.Compare(string left, string right)
        {
            Match leftMatch = Pattern.Match(left ?? "");
            Match rightMatch = Pattern.Match(right ?? "");
            if (!leftMatch.Success || !rightMatch.Success)
                return string.CompareOrdinal(left, right);

            for (int i = 1; i <= 3; i++)
            {
                int comparison = CompareNumber(leftMatch.Groups[i].Value, rightMatch.Groups[i].Value);
                if (comparison != 0)
                    return comparison;
            }

            Group leftPrerelease = leftMatch.Groups[4];
            Group rightPrerelease = rightMatch.Groups[4];
            if (!leftPrerelease.Success || !rightPrerelease.Success)
                return rightPrerelease.Success.CompareTo(leftPrerelease.Success);

            string[] leftParts = leftPrerelease.Value.Split('.');
            string[] rightParts = rightPrerelease.Value.Split('.');
            for (int i = 0; i < Math.Min(leftParts.Length, rightParts.Length); i++)
            {
                int comparison = ComparePrereleasePart(leftParts[i], rightParts[i]);
                if (comparison != 0)
                    return comparison;
            }

            return leftParts.Length.CompareTo(rightParts.Length);
        }

        internal static bool IsValid(string value)
        {
            Match match = Pattern.Match(value ?? "");
            if (!match.Success)
                return false;

            if (match.Groups[4].Success)
            {
                foreach (string part in match.Groups[4].Value.Split('.'))
                {
                    if (part.Length > 1 && part[0] == '0' && IsNumber(part))
                        return false;
                }
            }

            return true;
        }

        internal static bool MeetsMinimum(string version, string minimum)
        {
            return version == minimum ||
                   (IsValid(version) && IsValid(minimum) && Comparer.Compare(version, minimum) >= 0);
        }

        internal static string MinimumLabel(string minimum)
        {
            return IsValid(minimum) ? $"≥ {minimum}" : minimum;
        }

        private static int ComparePrereleasePart(string left, string right)
        {
            bool leftIsNumber = IsNumber(left);
            bool rightIsNumber = IsNumber(right);
            if (leftIsNumber != rightIsNumber)
                return rightIsNumber.CompareTo(leftIsNumber);

            return leftIsNumber ? CompareNumber(left, right) : string.CompareOrdinal(left, right);
        }

        private static bool IsNumber(string value)
        {
            foreach (char character in value)
            {
                if (character < '0' || character > '9')
                    return false;
            }

            return true;
        }

        private static int CompareNumber(string left, string right)
        {
            int lengthComparison = left.Length.CompareTo(right.Length);
            return lengthComparison == 0 ? string.CompareOrdinal(left, right) : lengthComparison;
        }
    }
}
