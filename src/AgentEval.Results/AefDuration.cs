// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors
// Licensed under the MIT License.

using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentEval.Results;

/// <summary>
/// An AEF duration ([ENC-9], contracts/aef/1/spec/02-encoding.md): whole days, hours, minutes and seconds,
/// shared by checkpoint freshness and run-plan timeout. P, then optionally &lt;n&gt;D, then optionally T with
/// optional &lt;n&gt;H, &lt;n&gt;M and &lt;n&gt;S in that order; each n one to five digits; at least one part, and no T
/// without a time part (P14D, PT90M, PT90S, PT1M30S, P1DT12H30M).
/// </summary>
public static class AefDuration
{
    private static readonly Regex Pattern = new(
        "^P(?=[0-9]|T[0-9])(?:([0-9]{1,5})D)?(?:T(?=[0-9])(?:([0-9]{1,5})H)?(?:([0-9]{1,5})M)?(?:([0-9]{1,5})S)?)?\\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The duration in seconds.</summary>
    /// <exception cref="FormatException">Anything that is not one (PT1.5S, P1W, PT1S1M, P1DT, six digits).</exception>
    public static long Seconds(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var match = Pattern.Match(text);
        if (!match.Success)
        {
            throw new FormatException($"Expected: whole days, hours, minutes and seconds, each at most five digits. Actual: '{text}'. Suggestions: use PT90S, PT1M30S or P1DT2H3M4S. Because: checkpoint freshness and plan timeout must preserve exact whole seconds.");
        }

        long Part(int group) => match.Groups[group].Success ? long.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
        return (Part(1) * 86_400) + (Part(2) * 3_600) + (Part(3) * 60) + Part(4);
    }
}
