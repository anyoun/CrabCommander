// Copyright (C) 2023-2026 Will Thomas
//
// This file is part of Crab Commander.
//
// Crab Commander is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as
// published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version.
//
// Crab Commander is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with Crab Commander.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Linq;
using CrabCommander.Common.Search;
using Xunit;

namespace CrabCommander.Tests.Search;

public class SearchQueryParserTests
{
    private static readonly DateTimeOffset FixedUtcNow = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void EmptyOrWhitespace_ProducesValidEmptyParsedQuery()
    {
        foreach (var input in new string?[] { null, "", "   \t  " })
        {
            var parsed = SearchQueryParser.Parse(input, FixedUtcNow);
            Assert.True(parsed.IsValid);
            Assert.False(parsed.HasContentFacet);
            Assert.False(parsed.HasContentQuery);
            Assert.Empty(parsed.NameTermGroups);
            Assert.Empty(parsed.SyntaxSpans);
            Assert.Empty(parsed.Errors);
            Assert.True(parsed.Recursive);
            Assert.True(parsed.RespectIgnoreFiles);
            Assert.False(parsed.IncludeHidden);
            Assert.False(parsed.FollowSymlinks);
            Assert.False(parsed.IncludeBinary);
            Assert.Equal(CaseSensitivityMode.Smart, parsed.CaseSensitivity);
        }
    }

    [Fact]
    public void BareTerms_ImplicitAndAndAndKeyword_CreateSeparateAndGroupsAndSpans()
    {
        var implicitAnd = SearchQueryParser.Parse("readme config", FixedUtcNow);
        Assert.True(implicitAnd.IsValid);
        Assert.Equal(2, implicitAnd.NameTermGroups.Count);
        Assert.Equal(["readme"], implicitAnd.NameTermGroups[0]);
        Assert.Equal(["config"], implicitAnd.NameTermGroups[1]);
        Assert.Equal(
            [SearchSyntaxTokenKind.BareTerm, SearchSyntaxTokenKind.BareTerm],
            implicitAnd.SyntaxSpans.Select(s => s.Kind).ToArray());

        var explicitAnd = SearchQueryParser.Parse("readme AND config", FixedUtcNow);
        Assert.True(explicitAnd.IsValid);
        Assert.Equal(2, explicitAnd.NameTermGroups.Count);
        Assert.Equal(["readme"], explicitAnd.NameTermGroups[0]);
        Assert.Equal(["config"], explicitAnd.NameTermGroups[1]);
        Assert.Equal(
            [SearchSyntaxTokenKind.BareTerm, SearchSyntaxTokenKind.AndKeyword, SearchSyntaxTokenKind.BareTerm],
            explicitAnd.SyntaxSpans.Select(s => s.Kind).ToArray());

        var filesQuery = explicitAnd.ToSearchFilesQuery(["/repo"]);
        Assert.Equal(string.Empty, filesQuery.Query);
        Assert.Equal(PatternMatchMode.Substring, filesQuery.MatchMode);
        Assert.Equal(2, filesQuery.NameTermGroups.Count);
    }

    [Fact]
    public void FacetValueLists_CommaAndOrCombineWithinGroup_WhileRepeatedFacetsAreSeparateGroups()
    {
        var commaParsed = SearchQueryParser.Parse("ext:cs,proto name:foo,bar type:code,document", FixedUtcNow);
        Assert.True(commaParsed.IsValid);
        Assert.Equal([["cs", "proto"]], commaParsed.ExtensionOrGroups);
        Assert.Equal([["foo", "bar"]], commaParsed.NameTermGroups);
        Assert.Equal(["code", "document"], commaParsed.IncludeTypes);
        Assert.Contains(commaParsed.SyntaxSpans, s => s.Kind == SearchSyntaxTokenKind.Operator);

        var filesFromComma = commaParsed.ToSearchFilesQuery(["/src"]);
        Assert.Equal(["*.cs", "*.proto"], filesFromComma.IncludeGlobs);
        Assert.Equal("code,document", filesFromComma.TypeFilter);

        var orParsed = SearchQueryParser.Parse("name:*.cs OR *.proto ext:ts OR js", FixedUtcNow);
        Assert.True(orParsed.IsValid);
        Assert.Equal([["*.cs", "*.proto"]], orParsed.NameTermGroups);
        Assert.Equal([["ts", "js"]], orParsed.ExtensionOrGroups);
        Assert.Equal(2, orParsed.SyntaxSpans.Count(s => s.Kind == SearchSyntaxTokenKind.Operator));

        var filesFromOr = orParsed.ToSearchFilesQuery(["/src"]);
        Assert.Equal(PatternMatchMode.Glob, filesFromOr.MatchMode);
        Assert.Equal(["*.ts", "*.js"], filesFromOr.IncludeGlobs);

        // OR followed by a new facet or AND does not swallow the next facet
        var orTerminated = SearchQueryParser.Parse("name:foo OR ext:cs", FixedUtcNow);
        Assert.True(orTerminated.IsValid);
        Assert.Equal([["foo"]], orTerminated.NameTermGroups);
        Assert.Equal([["cs"]], orTerminated.ExtensionOrGroups);
    }

    [Fact]
    public void Exclusions_MapPathNameExtAndTypeAndProduceExclusionSpans()
    {
        var parsed = SearchQueryParser.Parse(
            "-path:bin/,obj/ -name:*.generated.cs -ext:tmp,bak -type:dir,archive",
            FixedUtcNow);

        Assert.True(parsed.IsValid);
        Assert.Equal(["bin/", "obj/"], parsed.ExcludePathPrefixes);
        Assert.Equal(["*.generated.cs", "*.tmp", "*.bak"], parsed.ExcludeNamePatterns);
        Assert.Equal(["dirs", "archive"], parsed.ExcludeTypes);
        Assert.Equal(4, parsed.SyntaxSpans.Count(s => s.Kind == SearchSyntaxTokenKind.Exclusion));

        var filesQuery = parsed.ToSearchFilesQuery(["/repo"]);
        Assert.Equal(["bin/", "obj/"], filesQuery.ExcludeGlobs);
        Assert.Equal(["*.generated.cs", "*.tmp", "*.bak"], filesQuery.ExcludeNameGlobs);
        Assert.Equal("dirs,archive", filesQuery.ExcludeTypeFilter);

        var contentQuery = parsed.ToSearchContentQuery(["/repo"]);
        Assert.Equal(["bin/", "obj/"], contentQuery.ExcludeGlobs);
        Assert.Equal(["*.generated.cs", "*.tmp", "*.bak"], contentQuery.ExcludeNameGlobs);
        Assert.Equal("dirs,archive", contentQuery.ExcludeTypeFilter);
    }

    [Fact]
    public void QuotedPhrasesAndUnclosedTrailingQuotes_ArePreservedWithoutErrors()
    {
        var closed = SearchQueryParser.Parse(
            "\"hello world\" content:\"foo bar baz\" path:\"My Docs/Sub\" -path:\"Old Archive\"",
            FixedUtcNow);
        Assert.True(closed.IsValid);
        Assert.True(closed.HasContentQuery);
        Assert.Equal("foo bar baz", closed.ContentPattern);
        Assert.Equal([["hello world"]], closed.NameTermGroups);
        Assert.Equal(["My Docs/Sub"], closed.IncludePathPrefixes);
        Assert.Equal(["Old Archive"], closed.ExcludePathPrefixes);
        Assert.True(closed.SyntaxSpans.Count(s => s.Kind == SearchSyntaxTokenKind.QuotedPhrase) >= 4);

        // Live-typing unclosed quotes must not emit validation errors
        var unclosedBare = SearchQueryParser.Parse("\"live typing", FixedUtcNow);
        Assert.True(unclosedBare.IsValid);
        Assert.Equal([["live typing"]], unclosedBare.NameTermGroups);

        var unclosedContent = SearchQueryParser.Parse("ext:cs content:\"partial match", FixedUtcNow);
        Assert.True(unclosedContent.IsValid);
        Assert.True(unclosedContent.HasContentQuery);
        Assert.Equal("partial match", unclosedContent.ContentPattern);
    }

    [Fact]
    public void ContentAndRegexToggles_AndEmptySeededFacets_BehaveAsSpecified()
    {
        // Empty seeded content: or regex: is valid during live typing and does not activate content search
        var emptyContent = SearchQueryParser.Parse("content:", FixedUtcNow);
        Assert.True(emptyContent.IsValid);
        Assert.True(emptyContent.HasContentFacet);
        Assert.False(emptyContent.HasContentQuery);
        Assert.Equal(string.Empty, emptyContent.ContentPattern);

        var emptyRegex = SearchQueryParser.Parse("regex:", FixedUtcNow);
        Assert.True(emptyRegex.IsValid);
        Assert.True(emptyRegex.HasContentFacet);
        Assert.False(emptyRegex.HasContentQuery);

        // regex:true toggles content: into regex mode
        var toggledOn = SearchQueryParser.Parse("content:\"foo|bar\" regex:true", FixedUtcNow);
        Assert.True(toggledOn.IsValid);
        Assert.True(toggledOn.HasContentQuery);
        Assert.True(toggledOn.IsContentRegex);
        Assert.Equal("foo|bar", toggledOn.ContentPattern);
        Assert.Equal(true, toggledOn.RegexToggle);

        // regex:false keeps content: as literal even with regex metacharacters
        var toggledOff = SearchQueryParser.Parse("content:\"[unclosed\" regex:false", FixedUtcNow);
        Assert.True(toggledOff.IsValid);
        Assert.True(toggledOff.HasContentQuery);
        Assert.False(toggledOff.IsContentRegex);
        Assert.Equal("[unclosed", toggledOff.ContentPattern);
        Assert.Equal(false, toggledOff.RegexToggle);

        // Explicit regex:<pattern> enables regex mode directly
        var explicitRegex = SearchQueryParser.Parse(@"regex:fn_\d+", FixedUtcNow);
        Assert.True(explicitRegex.IsValid);
        Assert.True(explicitRegex.HasContentQuery);
        Assert.True(explicitRegex.IsContentRegex);
        Assert.Equal(@"fn_\d+", explicitRegex.ContentPattern);

        // Quoted "true" inside regex:"true" is treated as a literal pattern, not a boolean toggle
        var quotedTruePattern = SearchQueryParser.Parse("regex:\"true\"", FixedUtcNow);
        Assert.True(quotedTruePattern.IsValid);
        Assert.True(quotedTruePattern.IsContentRegex);
        Assert.Equal("true", quotedTruePattern.ContentPattern);
        Assert.Null(quotedTruePattern.RegexToggle);
    }

    [Theory]
    [InlineData("size:>10kb", 10241L, null)]
    [InlineData("size:>=1mb", 1048576L, null)]
    [InlineData("size:<2gb", null, 2L * 1024L * 1024L * 1024L - 1L)]
    [InlineData("size:<=512b", null, 512L)]
    [InlineData("size:=256", 256L, 256L)]
    [InlineData("size:1kb..2mb", 1024L, 2097152L)]
    [InlineData("size:..10kb", null, 10240L)]
    [InlineData("size:10kb..", 10240L, null)]
    public void SizeFacet_ParsesComparisonsUnitsAndRanges(string query, long? expectedMin, long? expectedMax)
    {
        var parsed = SearchQueryParser.Parse(query, FixedUtcNow);
        Assert.True(parsed.IsValid);
        Assert.Equal(expectedMin, parsed.MinSizeBytes);
        Assert.Equal(expectedMax, parsed.MaxSizeBytes);

        var files = parsed.ToSearchFilesQuery();
        Assert.Equal(expectedMin, files.MinSizeBytes);
        Assert.Equal(expectedMax, files.MaxSizeBytes);

        var content = parsed.ToSearchContentQuery();
        Assert.Equal(expectedMin, content.MinSizeBytes);
        Assert.Equal(expectedMax, content.MaxSizeBytes);
    }

    [Fact]
    public void ModifiedFacet_ParsesRelativeAgesIsoDatesComparisonsAndRanges()
    {
        var age24h = SearchQueryParser.Parse("modified:24h", FixedUtcNow);
        Assert.True(age24h.IsValid);
        Assert.Equal(FixedUtcNow.AddHours(-24).UtcTicks, age24h.MinModifiedUtcTicks);
        Assert.Null(age24h.MaxModifiedUtcTicks);

        var age7d = SearchQueryParser.Parse("modified:7d", FixedUtcNow);
        Assert.True(age7d.IsValid);
        Assert.Equal(FixedUtcNow.AddDays(-7).UtcTicks, age7d.MinModifiedUtcTicks);

        var ageOlder = SearchQueryParser.Parse("modified:>2w", FixedUtcNow);
        Assert.True(ageOlder.IsValid);
        Assert.Null(ageOlder.MinModifiedUtcTicks);
        Assert.Equal(FixedUtcNow.AddDays(-14).UtcTicks - 1, ageOlder.MaxModifiedUtcTicks);

        var isoRange = SearchQueryParser.Parse("modified:2026-12-01..2026-12-15", FixedUtcNow);
        Assert.True(isoRange.IsValid);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks, isoRange.MinModifiedUtcTicks);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero).UtcTicks - 1, isoRange.MaxModifiedUtcTicks);

        var isoGteLt = SearchQueryParser.Parse("modified:>=2026-12-01 modified:<2026-12-15", FixedUtcNow);
        Assert.True(isoGteLt.IsValid);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks, isoGteLt.MinModifiedUtcTicks);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero).UtcTicks - 1, isoGteLt.MaxModifiedUtcTicks);
    }

    [Fact]
    public void OptionsAndMetadataFacets_MapAccuratelyToFilesAndContentQueries()
    {
        var parsed = SearchQueryParser.Parse(
            "*.cs path:src/Common subfolders:false gitignore:no hidden:true symlinks:1 case:sensitive binary:on type:code",
            FixedUtcNow);

        Assert.True(parsed.IsValid);
        Assert.False(parsed.Recursive);
        Assert.False(parsed.RespectIgnoreFiles);
        Assert.True(parsed.IncludeHidden);
        Assert.True(parsed.FollowSymlinks);
        Assert.Equal(CaseSensitivityMode.Sensitive, parsed.CaseSensitivity);
        Assert.True(parsed.IncludeBinary);
        Assert.Equal(["src/Common"], parsed.IncludePathPrefixes);
        Assert.Equal(["code"], parsed.IncludeTypes);

        var files = parsed.ToSearchFilesQuery(["/repo"], activeDirectoryHint: "/repo/src", maxResults: 500);
        Assert.Equal(["/repo"], files.RootPaths);
        Assert.Equal("/repo/src", files.ActiveDirectoryHint);
        Assert.Equal("*.cs", files.Query);
        Assert.Equal(PatternMatchMode.Glob, files.MatchMode);
        Assert.False(files.Recursive);
        Assert.Equal(1, files.MaxDepth);
        Assert.False(files.RespectIgnoreFiles);
        Assert.True(files.IncludeHidden);
        Assert.True(files.FollowSymlinks);
        Assert.Equal(CaseSensitivityMode.Sensitive, files.CaseSensitivity);
        Assert.Equal(["src/Common"], files.IncludePathPrefixes);
        Assert.Equal("code", files.TypeFilter);
        Assert.Equal(500, files.MaxResults);

        var content = parsed.ToSearchContentQuery(["/repo"], wholeWord: true, contextLines: 2);
        Assert.False(content.Recursive);
        Assert.Equal(1, content.MaxDepth);
        Assert.False(content.RespectIgnoreFiles);
        Assert.True(content.IncludeHidden);
        Assert.True(content.FollowSymlinks);
        Assert.True(content.IncludeBinary);
        Assert.True(content.WholeWord);
        Assert.Equal(2, content.ContextLines);
        Assert.Equal(CaseSensitivityMode.Sensitive, content.CaseSensitivity);
        Assert.Equal(["src/Common"], content.IncludePathPrefixes);
        Assert.Equal("code", content.TypeFilter);

        var dirsOnly = SearchQueryParser.Parse("type:folder", FixedUtcNow).ToSearchFilesQuery();
        Assert.True(dirsOnly.FoldersOnly);
        Assert.Equal("dirs", dirsOnly.TypeFilter);
    }

    [Theory]
    [InlineData("content:todo type:dir", "contradictory_type_and_content")]
    [InlineData("regex:todo type:symlink", "contradictory_type_and_content")]
    [InlineData("regex:[unclosed", "invalid_regex")]
    [InlineData("content:(?<=a+)b regex:true", "invalid_regex")]
    [InlineData("size:", "invalid_size")]
    [InlineData("size:abc", "invalid_size")]
    [InlineData("size:2mb..1kb", "invalid_size_range")]
    [InlineData("modified:", "invalid_date")]
    [InlineData("modified:not-a-date", "invalid_date")]
    [InlineData("modified:2028y", "invalid_date")]
    [InlineData("modified:999999d", "invalid_date")]
    [InlineData("modified:999999999999d", "invalid_date")]
    [InlineData("modified:1e300h", "invalid_date")]
    [InlineData("modified:2026-12-15..2026-12-01", "invalid_date_range")]
    [InlineData("type:unknownkind", "invalid_type")]
    [InlineData("hidden:maybe", "invalid_boolean")]
    [InlineData("case:weird", "invalid_case")]
    public void ValidationErrors_FlagMalformedAndContradictoryQueries(string query, string expectedCode)
    {
        var parsed = SearchQueryParser.Parse(query, FixedUtcNow);
        Assert.False(parsed.IsValid);
        Assert.Contains(parsed.Errors, e => e.Code == expectedCode);
    }

    [Fact]
    public void MidTokenQuotedFacetValues_UnwrapQuotesConsistently()
    {
        var contentMid = SearchQueryParser.Parse("content:\"foo\"bar", FixedUtcNow);
        Assert.True(contentMid.IsValid);
        Assert.Equal("foobar", contentMid.ContentPattern);

        var contentWrapped = SearchQueryParser.Parse("content:a\"b c\"d", FixedUtcNow);
        Assert.True(contentWrapped.IsValid);
        Assert.Equal("ab cd", contentWrapped.ContentPattern);

        var nameMid = SearchQueryParser.Parse("name:\"foo\"bar", FixedUtcNow);
        Assert.True(nameMid.IsValid);
        Assert.Equal([["foobar"]], nameMid.NameTermGroups);
    }

    [Fact]
    public void ContentWithMixedDirAndCodeTypes_IsAllowed()
    {
        var parsed = SearchQueryParser.Parse("content:needle type:dir,code", FixedUtcNow);
        Assert.True(parsed.IsValid);
        Assert.Empty(parsed.Errors);
    }

    [Fact]
    public void Extensions_AlwaysNormalizeToLowercase_EvenWithUppercaseTokens()
    {
        var parsed = SearchQueryParser.Parse("ext:CS,Ts -ext:PDB case:sensitive", FixedUtcNow);
        Assert.True(parsed.IsValid);
        Assert.Equal([["cs", "ts"]], parsed.ExtensionOrGroups);

        var filesQuery = parsed.ToSearchFilesQuery();
        Assert.Equal(["*.cs", "*.ts"], filesQuery.IncludeGlobs);
        Assert.Equal(["*.pdb"], filesQuery.ExcludeNameGlobs);

        var contentQuery = parsed.ToSearchContentQuery();
        Assert.Equal(["*.cs", "*.ts"], contentQuery.IncludeGlobs);
        Assert.Equal(["*.pdb"], contentQuery.ExcludeNameGlobs);
    }

    [Theory]
    [InlineData("content:foo OR bar")]
    [InlineData("size:>1mb OR <10kb")]
    [InlineData("OR foo")]
    public void UnquotedOrOutsideListFacet_EmitsInvalidOrOperatorErrorWithoutAddingBareTerm(string query)
    {
        var parsed = SearchQueryParser.Parse(query, FixedUtcNow);
        Assert.False(parsed.IsValid);
        Assert.Contains(parsed.Errors, e => e.Code == "invalid_or_operator");
        Assert.Contains(parsed.SyntaxSpans, s => s.Kind == SearchSyntaxTokenKind.Error && query.Substring(s.Start, s.Length) == "OR");
        Assert.DoesNotContain(parsed.NameTermGroups, group => group.Contains("OR", StringComparer.Ordinal));
    }

    [Fact]
    public void QuotedOrAndLowercaseOr_RemainLiteralNameTerms()
    {
        var quoted = SearchQueryParser.Parse("content:foo \"OR\"", FixedUtcNow);
        Assert.True(quoted.IsValid);
        Assert.Equal([["OR"]], quoted.NameTermGroups);

        var lowercase = SearchQueryParser.Parse("content:foo or", FixedUtcNow);
        Assert.True(lowercase.IsValid);
        Assert.Equal([["or"]], lowercase.NameTermGroups);
    }

    [Theory]
    [InlineData("size:2mb..1kb", "invalid_size_range")]
    [InlineData("modified:2026-12-15..2026-12-01", "invalid_date_range")]
    [InlineData("content:todo type:dir", "contradictory_type_and_content")]
    public void RangeAndContradictionErrors_MarkOffendingSpansAsError(string query, string expectedCode)
    {
        var parsed = SearchQueryParser.Parse(query, FixedUtcNow);
        Assert.False(parsed.IsValid);
        Assert.Contains(parsed.Errors, e => e.Code == expectedCode);
        Assert.Contains(parsed.SyntaxSpans, s => s.Kind == SearchSyntaxTokenKind.Error);
    }

    [Fact]
    public void CaseFacet_SupportsTrueAndFalseAliases()
    {
        var caseTrue = SearchQueryParser.Parse("case:true needle", FixedUtcNow);
        Assert.True(caseTrue.IsValid);
        Assert.Equal(CaseSensitivityMode.Sensitive, caseTrue.CaseSensitivity);
        Assert.Contains(caseTrue.SyntaxSpans, s => s.Kind == SearchSyntaxTokenKind.Value && "case:true needle".Substring(s.Start, s.Length) == "true");

        var caseFalse = SearchQueryParser.Parse("case:false needle", FixedUtcNow);
        Assert.True(caseFalse.IsValid);
        Assert.Equal(CaseSensitivityMode.Insensitive, caseFalse.CaseSensitivity);
        Assert.Contains(caseFalse.SyntaxSpans, s => s.Kind == SearchSyntaxTokenKind.Value && "case:false needle".Substring(s.Start, s.Length) == "false");

        var invalid = SearchQueryParser.Parse("case:maybe needle", FixedUtcNow);
        Assert.False(invalid.IsValid);
        Assert.Contains(invalid.Errors, e => e.Code == "invalid_case");
        Assert.Contains(invalid.SyntaxSpans, s => s.Kind == SearchSyntaxTokenKind.Error);
    }
}
