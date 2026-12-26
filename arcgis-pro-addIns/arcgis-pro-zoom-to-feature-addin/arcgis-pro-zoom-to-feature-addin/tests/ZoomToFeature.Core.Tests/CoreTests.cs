using System;
using System.Linq;
using Xunit;
using ZoomToFeature.Core;

namespace ZoomToFeature.Core.Tests
{
  public class IdListParserTests
  {
    [Fact]
    public void Splits_commas_semicolons_tabs_and_lines()
    {
      var r = IdListParser.Parse("A-1, A-2;A-3\tA-4\r\nA-5\nA-6", IdFieldKind.Text);
      Assert.Equal(new[] { "A-1", "A-2", "A-3", "A-4", "A-5", "A-6" }, r.Ids);
    }

    [Fact]
    public void Text_keeps_inner_spaces()
    {
      var r = IdListParser.Parse("  MP 12.5 , Valve 7 ", IdFieldKind.Text);
      Assert.Equal(new[] { "MP 12.5", "Valve 7" }, r.Ids);
    }

    [Fact]
    public void Numbers_also_split_on_spaces()
    {
      var r = IdListParser.Parse("101 102  103,104", IdFieldKind.Integer);
      Assert.Equal(new[] { "101", "102", "103", "104" }, r.Ids);
    }

    [Fact]
    public void Removes_quotes_and_duplicates_in_order()
    {
      var r = IdListParser.Parse("'A1', \"A2\", A1, A3, A2", IdFieldKind.Text);
      Assert.Equal(new[] { "A1", "A2", "A3" }, r.Ids);
      Assert.Equal(2, r.DuplicatesRemoved);
    }

    [Fact]
    public void Empty_text_gives_no_ids()
    {
      Assert.Empty(IdListParser.Parse("  , ;\n", IdFieldKind.Text).Ids);
      Assert.Empty(IdListParser.Parse(null, IdFieldKind.Integer).Ids);
    }

    [Fact]
    public void Caps_at_the_limit_and_says_so()
    {
      var text = string.Join(",", Enumerable.Range(1, 25));
      var r = IdListParser.Parse(text, IdFieldKind.Integer, maxIds: 10);
      Assert.Equal(10, r.Ids.Count);
      Assert.Equal(25, r.TotalFound);
      Assert.True(r.Truncated);
    }

    [Fact]
    public void Summarize_shortens_long_lists()
    {
      Assert.Equal("1, 2, 3", IdListParser.Summarize(new[] { "1", "2", "3" }));
      Assert.Equal("1, 2 and 3 more", IdListParser.Summarize(new[] { "1", "2", "3", "4", "5" }, 2));
    }
  }

  public class IdQueryBuilderTests
  {
    [Fact]
    public void Text_ignores_case_by_default()
    {
      var q = IdQueryBuilder.Build("FACILITYID", IdFieldKind.Text, new[] { "abc-1", "ABC-2" });
      Assert.Equal("UPPER(FACILITYID) IN ('ABC-1','ABC-2')", Assert.Single(q.WhereClauses));
    }

    [Fact]
    public void Text_match_case_uses_plain_equals()
    {
      var q = IdQueryBuilder.Build("FACILITYID", IdFieldKind.Text, new[] { "abc-1" }, matchCase: true);
      Assert.Equal("FACILITYID = 'abc-1'", Assert.Single(q.WhereClauses));
    }

    [Fact]
    public void Text_doubles_single_quotes()
    {
      var q = IdQueryBuilder.Build("NAME", IdFieldKind.Text, new[] { "O'Brien Station" }, matchCase: true);
      Assert.Equal("NAME = 'O''Brien Station'", Assert.Single(q.WhereClauses));
    }

    [Fact]
    public void Injection_attempt_stays_inside_the_string()
    {
      var q = IdQueryBuilder.Build("ID", IdFieldKind.Text, new[] { "x' OR '1'='1" }, matchCase: true);
      Assert.Equal("ID = 'x'' OR ''1''=''1'", Assert.Single(q.WhereClauses));
    }

    [Fact]
    public void Ignore_case_merges_ids_that_differ_only_by_case()
    {
      var q = IdQueryBuilder.Build("ID", IdFieldKind.Text, new[] { "abc", "ABC" });
      Assert.Single(q.Keys);
      Assert.Equal("UPPER(ID) = 'ABC'", Assert.Single(q.WhereClauses));
    }

    [Fact]
    public void Integer_field_rejects_text_and_accepts_whole_decimals()
    {
      var q = IdQueryBuilder.Build("ASSETID", IdFieldKind.Integer, new[] { "12", "A7", "13.0", "-4", "1.5" });
      Assert.Equal("ASSETID IN (12,13,-4)", Assert.Single(q.WhereClauses));
      Assert.Equal(new[] { "A7", "1.5" }, q.InvalidIds);
    }

    [Fact]
    public void Integer_keys_merge_7_and_7_point_0()
    {
      var q = IdQueryBuilder.Build("ID", IdFieldKind.Integer, new[] { "7", "7.0" });
      Assert.Single(q.Keys);
      Assert.Equal("7", q.Keys[0].Value);
    }

    [Fact]
    public void Real_field_uses_invariant_decimal_point()
    {
      var q = IdQueryBuilder.Build("MP", IdFieldKind.Real, new[] { "12.5", "3" });
      Assert.Equal("MP IN (12.5,3)", Assert.Single(q.WhereClauses));
    }

    [Fact]
    public void Guid_field_normalizes_braces_and_case()
    {
      var q = IdQueryBuilder.Build("GlobalID", IdFieldKind.Guid, new[] { "0a1b2c3d-1111-2222-3333-444455556666", "nope" });
      Assert.Equal("GlobalID = '{0A1B2C3D-1111-2222-3333-444455556666}'", Assert.Single(q.WhereClauses));
      Assert.Equal(new[] { "nope" }, q.InvalidIds);
    }

    [Fact]
    public void Splits_into_batches()
    {
      var ids = Enumerable.Range(1, 1001).Select(i => i.ToString()).ToList();
      var q = IdQueryBuilder.Build("OBJECTID", IdFieldKind.Integer, ids, batchSize: 500);
      Assert.Equal(3, q.WhereClauses.Count);
      Assert.Equal(500, q.WhereClauses[0].Split(',').Length);
      Assert.Equal("OBJECTID = 1001", q.WhereClauses[2]);
    }

    [Fact]
    public void All_invalid_gives_no_clauses()
    {
      var q = IdQueryBuilder.Build("ID", IdFieldKind.Integer, new[] { "x", "y" });
      Assert.Empty(q.WhereClauses);
      Assert.Equal(2, q.InvalidIds.Count);
    }

    [Theory]
    [InlineData((short)5, "5")]
    [InlineData(5, "5")]
    [InlineData(5L, "5")]
    [InlineData(5.0, "5")]
    [InlineData("5", "5")]
    public void Integer_keys_from_row_values(object value, string expected)
    {
      Assert.Equal(expected, IdQueryBuilder.KeyForValue(value, IdFieldKind.Integer, false));
    }

    [Fact]
    public void Keys_from_row_values_for_other_kinds()
    {
      Assert.Equal("ABC-1", IdQueryBuilder.KeyForValue("abc-1 ", IdFieldKind.Text, false));
      Assert.Equal("abc-1", IdQueryBuilder.KeyForValue("abc-1", IdFieldKind.Text, true));
      Assert.Null(IdQueryBuilder.KeyForValue(null, IdFieldKind.Text, false));
      Assert.Null(IdQueryBuilder.KeyForValue(DBNull.Value, IdFieldKind.Integer, false));
      var g = Guid.Parse("0a1b2c3d-1111-2222-3333-444455556666");
      Assert.Equal("{0A1B2C3D-1111-2222-3333-444455556666}", IdQueryBuilder.KeyForValue(g, IdFieldKind.Guid, false));
      Assert.Equal("{0A1B2C3D-1111-2222-3333-444455556666}", IdQueryBuilder.KeyForValue("{0a1b2c3d-1111-2222-3333-444455556666}", IdFieldKind.Guid, false));
      Assert.Equal("12.5", IdQueryBuilder.KeyForValue(12.5, IdFieldKind.Real, false));
      Assert.Equal("12.5", IdQueryBuilder.KeyForValue(12.5f, IdFieldKind.Real, false));
    }

    [Fact]
    public void Row_keys_match_input_keys()
    {
      var q = IdQueryBuilder.Build("ID", IdFieldKind.Integer, new[] { "42" });
      Assert.Equal(q.Keys[0].Key, q.KeyForValue(42));
    }
  }

  public class MatchTallyTests
  {
    [Fact]
    public void Groups_rows_by_typed_id_and_lists_missing()
    {
      var q = IdQueryBuilder.Build("ID", IdFieldKind.Text, new[] { "a1", "B2", "c3" });
      var rows = new[] { (10L, "A1"), (11L, "B2"), (12L, "B2") };
      var t = MatchTally.Create(q, rows);

      Assert.Equal(new[] { "a1", "B2" }, t.Found.Select(f => f.Id));
      Assert.Equal(new long[] { 11, 12 }, t.Found[1].ObjectIds);
      Assert.Equal(new[] { "c3" }, t.NotFound);
      Assert.Equal(new long[] { 10, 11, 12 }, t.AllObjectIds);
      Assert.Equal("B2", Assert.Single(t.Duplicates).Id);
    }

    [Fact]
    public void Same_feature_from_two_batches_counts_once()
    {
      var q = IdQueryBuilder.Build("ID", IdFieldKind.Integer, new[] { "1" });
      var t = MatchTally.Create(q, new[] { (5L, "1"), (5L, "1") });
      Assert.Single(t.AllObjectIds);
      Assert.Single(t.Found[0].ObjectIds);
    }

    [Fact]
    public void Nothing_found()
    {
      var q = IdQueryBuilder.Build("ID", IdFieldKind.Integer, new[] { "1", "2" });
      var t = MatchTally.Create(q, Array.Empty<(long, string)>());
      Assert.Empty(t.Found);
      Assert.Equal(new[] { "1", "2" }, t.NotFound);
    }
  }

  public class IdFieldGuesserTests
  {
    [Fact]
    public void Prefers_facility_id()
    {
      var name = IdFieldGuesser.Guess(new[] { ("OBJECTID", true), ("NAME", false), ("Facility_ID", false), ("ASSETID", false) });
      Assert.Equal("Facility_ID", name);
    }

    [Fact]
    public void Falls_back_to_a_field_ending_in_id()
    {
      var name = IdFieldGuesser.Guess(new[] { ("OBJECTID", true), ("GlobalID", false), ("created_user", false), ("WELL_ID", false) });
      Assert.Equal("WELL_ID", name);
    }

    [Fact]
    public void Handles_joined_field_names()
    {
      var name = IdFieldGuesser.Guess(new[] { ("Pipes.OBJECTID", true), ("Pipes.ASSETID", false) });
      Assert.Equal("Pipes.ASSETID", name);
    }

    [Fact]
    public void Uses_objectid_when_nothing_else_fits()
    {
      Assert.Equal("OBJECTID", IdFieldGuesser.Guess(new[] { ("OBJECTID", true), ("NAME", false), ("GlobalID", false) }));
      Assert.Null(IdFieldGuesser.Guess(Array.Empty<(string, bool)>()));
    }
  }

  public class ScaleTextTests
  {
    [Theory]
    [InlineData("1:1,200", 1200)]
    [InlineData("1:1200", 1200)]
    [InlineData("2400", 2400)]
    [InlineData(" 1 : 500 ", 500)]
    public void Reads_scales(string text, double expected)
    {
      Assert.True(ScaleText.TryParse(text, out var s));
      Assert.Equal(expected, s);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    public void Rejects_bad_scales(string text)
    {
      Assert.False(ScaleText.TryParse(text, out _));
    }
  }
}
