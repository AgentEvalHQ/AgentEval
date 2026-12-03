// SPDX-License-Identifier: MIT
// Copyright (c) 2026 AgentEval Contributors

using System.CommandLine;
using System.Text;
using AgentEval.Memory.External.Models;

namespace AgentEval.Cli.Infrastructure;

internal sealed class MemoryQuestionArguments
{
    private static readonly UTF8Encoding QuestionFileEncoding = new(
        encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);

    private readonly Option<string[]> _ids = new("--question-ids")
    {
        Arity = ArgumentArity.OneOrMore,
        AllowMultipleArgumentsPerToken = true,
        Description = "Run exactly these case-sensitive question IDs in the supplied order."
    };

    private readonly Option<FileInfo?> _file = new("--question-ids-file")
    {
        Description = "Read an exact question selection from a UTF-8 file with one ID per line."
    };

    internal MemoryQuestionArguments(Command command)
    {
        command.Add(_ids);
        command.Add(_file);
    }

    internal async Task<(IReadOnlyList<string>? Ids, bool Error)> ReadAsync(ParseResult parsed, CancellationToken ct)
    {
        string[]? ids = parsed.GetResult(_ids) is null ? null : parsed.GetValue(_ids);
        if (parsed.GetValue(_file) is { } file)
        {
            if (ids is not null)
            {
                Console.Error.WriteLine("Use either --question-ids or --question-ids-file.");
                return (null, true);
            }
            try
            {
                using var reader = new StreamReader(file.FullName, QuestionFileEncoding, detectEncodingFromByteOrderMarks: false);
                var lines = new List<string>();
                while (await reader.ReadLineAsync(ct) is { } line)
                    lines.Add(line);
                ids = lines.ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                Console.Error.WriteLine("Could not read --question-ids-file. Supply a readable UTF-8 file.");
                return (null, true);
            }
        }

        if (ids is null)
            return (null, false);
        try
        {
            new ExternalBenchmarkOptions { QuestionIds = ids }.Validate();
            return (ids, false);
        }
        catch (BenchmarkQuestionSelectionException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return (null, true);
        }
    }
}
