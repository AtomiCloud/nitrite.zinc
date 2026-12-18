using Domain.Pii;
using FluentAssertions;

namespace UnitTest.Pii;

// Pure functions: arrange (input) / act (mask) / assert (exact output). The
// argon mock-zinc copies these tables 1:1, so the formats are pinned here.
public class PiiMaskTests
{
  public static TheoryData<string?, string> Names =>
    new()
    {
      { "LIM MEI LING", "LIM M** L***" },
      { "LIM A B", "LIM * *" },
      { "TAN J", "TAN *" },
      { "TAN AH KOW", "TAN A* K**" },
      { "Alice", "A****" },
      { "Al", "A***" },
      { "A", "A***" },
      { "  LIM   MEI  ", "LIM M**" },
      { "LIM\tMEI\nLING", "LIM M** L***" },
      { "LIM M", "LIM *" },
      { "LIM MEI LING TAN", "LIM M** L*** T**" },
      // unicode: whole characters, never half a surrogate pair or a split accent
      { "陈 大文", "陈 大*" },
      { "陈大文", "陈***" },
      { "JOSÉ GARCÍA", "JOSÉ G*****" },
      { "𝔸𝔹 𝕮𝕯𝕰", "𝔸𝔹 𝕮**" },
      { "émile DUPONT", "émile D*****" },
      { null, "" },
      { "", "" },
      { "   ", "" },
    };

  [Theory]
  [MemberData(nameof(Names))]
  public void Name_keeps_the_first_word_and_one_letter_of_each_later_word(string? input, string expected)
  {
    var masked = PiiMask.Name(input);

    masked.Should().Be(expected);
  }

  public static TheoryData<string?, string> Passports =>
    new()
    {
      { "E7612341B", "E76****1B" },
      { "A1234567", "A12***67" },
      { "P123456", "P12**56" },
      { "ABC123", "ABC*23" },
      { "AB123", "A****" },
      { "AB", "A*" },
      { "A", "A*" },
      { "  E7612341B  ", "E76****1B" },
      { "護照12345678", "護照1*****78" },
      { null, "" },
      { "", "" },
      { "   ", "" },
    };

  [Theory]
  [MemberData(nameof(Passports))]
  public void Passport_keeps_first_three_and_last_two_characters(string? input, string expected)
  {
    var masked = PiiMask.Passport(input);

    masked.Should().Be(expected);
  }

  public static TheoryData<string?, string> Emails =>
    new()
    {
      { "john@example.com", "j***@e***.com" },
      { "JOHN.DOE@Example.Co.UK", "J***@E***.UK" },
      { "a@b.io", "a***@b***.io" },
      { "  john@example.com  ", "j***@e***.com" },
      { "user+tag@mail.example.org", "u***@m***.org" },
      { "john@localhost", "j***@l***" },
      { "李雷@例子.中国", "李***@例***.中国" },
      { "not-an-email", "n***" },
      { "@example.com", "@***" },
      { "john@", "j***" },
      { "john@exa_mple.com", "j***@***" },
      { "john@example..com", "j***@***" },
      { "john@.com", "j***@***" },
      { "john@-x.com", "j***@***" },
      { "john@..", "j***@***" },
      { null, "" },
      { "", "" },
      { "   ", "" },
    };

  [Theory]
  [MemberData(nameof(Emails))]
  public void Email_keeps_one_letter_each_side_and_the_tld(string? input, string expected)
  {
    var masked = PiiMask.Email(input);

    masked.Should().Be(expected);
  }

  public static TheoryData<string?, string> Phones =>
    new()
    {
      { "+6591234567", "+659*****67" },
      { "+65 9123 4567", "+659*****67" },
      { "+60-12-3456789", "+601******89" },
      { "91234567", "******67" },
      { "(65) 9123-4567", "********67" },
      { "+1234567", "+123**67" },
      { "+12345", "+1**45" },
      { "12345", "***45" },
      { "1234", "****" },
      { "+12", "+**" },
      { "+", "+" },
      { "ab123456", "******56" },
      { null, "" },
      { "", "" },
      { "  ", "" },
    };

  [Theory]
  [MemberData(nameof(Phones))]
  public void Phone_keeps_plus_and_country_code_and_last_two(string? input, string expected)
  {
    var masked = PiiMask.Phone(input);

    masked.Should().Be(expected);
  }

  [Fact]
  public void Every_mask_is_stable_for_the_same_input()
  {
    var name = "LIM MEI LING";
    var passport = "E7612341B";
    var email = "john@example.com";
    var phone = "+6591234567";

    var first = (PiiMask.Name(name), PiiMask.Passport(passport), PiiMask.Email(email), PiiMask.Phone(phone));
    var second = (PiiMask.Name(name), PiiMask.Passport(passport), PiiMask.Email(email), PiiMask.Phone(phone));

    second.Should().Be(first);
  }

  // the hidden characters are replaced, never moved or hashed: two inputs that
  // differ only in hidden positions collide, so nothing about them survives
  [Fact]
  public void Hidden_characters_leave_no_trace()
  {
    PiiMask.Passport("E7612341B").Should().Be(PiiMask.Passport("E76AAAA1B"));
    PiiMask.Name("LIM MEI LING").Should().Be(PiiMask.Name("LIM MAX LAND"));
    PiiMask.Email("john@example.com").Should().Be(PiiMask.Email("jack@elephant.com"));
    PiiMask.Phone("+6591234567").Should().Be(PiiMask.Phone("+6599999967"));
  }

  [Theory]
  [InlineData("\ud800")]
  [InlineData("\udc00abc")]
  [InlineData("a\u0000b c\u0000d")]
  [InlineData("@@@@")]
  [InlineData("++++++")]
  [InlineData("....")]
  public void Garbage_never_throws(string input)
  {
    var act = () =>
    {
      PiiMask.Name(input);
      PiiMask.Passport(input);
      PiiMask.Email(input);
      PiiMask.Phone(input);
    };

    act.Should().NotThrow();
  }

  [Fact]
  public void A_very_long_name_is_masked_without_trouble()
  {
    var input = string.Join(' ', Enumerable.Repeat("ABCDEFGHIJ", 5000));

    var masked = PiiMask.Name(input);

    masked.Should().StartWith("ABCDEFGHIJ A*********");
    masked.Should().NotContain("BCDEFGHIJ B");
  }
}
