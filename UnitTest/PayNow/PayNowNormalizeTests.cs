using Domain.PayNow;
using Domain.Pii;

namespace UnitTest.PayNow;

// The payout profile's two inputs are normalised before they are stored, because refunds are
// sent to exactly what is stored.
public class PayNowNormalizeTests
{
  [Theory]
  [InlineData("91234567", "+6591234567")]
  [InlineData("81234567", "+6581234567")]
  [InlineData("+6591234567", "+6591234567")]
  [InlineData("6591234567", "+6591234567")]
  [InlineData("+65 9123 4567", "+6591234567")]
  [InlineData("9123-4567", "+6591234567")]
  [InlineData("  +65-9123-4567 ", "+6591234567")]
  [InlineData("65 8123 4567", "+6581234567")]
  public void Phone_accepts_a_singapore_mobile_in_every_common_spelling(string raw, string expected)
  {
    PayNowPhone.Normalize(raw).Should().Be(expected);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("   ")]
  [InlineData("61234567")] // landline: starts with 6
  [InlineData("71234567")] // starts with 7
  [InlineData("9123456")] // 7 digits
  [InlineData("912345678")] // 9 digits
  [InlineData("+659123456")] // too short after the code
  [InlineData("+65912345678")] // too long after the code
  [InlineData("+6091234567")] // not the Singapore code
  [InlineData("+4491234567")]
  [InlineData("6691234567")] // 66 is not 65
  [InlineData("65-6123-4567")] // landline behind the code
  [InlineData("9123 4567 8")]
  [InlineData("9123x4567")]
  [InlineData("(65) 9123 4567")]
  [InlineData("+ 6591234567 +")]
  [InlineData("٩١٢٣٤٥٦٧")] // non-ASCII digits are not digits here
  [InlineData("9123.4567")]
  public void Phone_rejects_everything_else(string? raw)
  {
    PayNowPhone.Normalize(raw).Should().BeNull();
  }

  [Fact]
  public void Phone_rejects_an_absurdly_long_input_without_trying_to_parse_it()
  {
    PayNowPhone.Normalize(new string('9', 5000)).Should().BeNull();
  }

  [Theory]
  [InlineData("Tan Wei Ming", "Tan Wei Ming")]
  [InlineData("  Tan   Wei\tMing \n", "Tan Wei Ming")]
  [InlineData("O'Brien-Smith, Jr.", "O'Brien-Smith, Jr.")]
  [InlineData("Tan s/o Kumar (Raj) @ Ah Beng", "Tan s/o Kumar (Raj) @ Ah Beng")]
  [InlineData("陈伟明", "陈伟明")]
  [InlineData("José Ñandú", "José Ñandú")]
  [InlineData("முத்து குமார்", "முத்து குமார்")] // letters + combining marks
  [InlineData("Ab", "Ab")]
  public void Legal_name_is_trimmed_and_collapsed(string raw, string expected)
  {
    PayNowLegalName.Normalize(raw).Should().Be(expected);
  }

  [Fact]
  public void Legal_name_composes_combining_accents()
  {
    // 'e' + combining acute -> the single composed letter
    PayNowLegalName.Normalize("José").Should().Be("José");
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("   ")]
  [InlineData("A")] // too short
  [InlineData(" A ")]
  [InlineData("Tan 123")] // digits
  [InlineData("Tan <script>")]
  [InlineData("Tan; DROP")]
  [InlineData("Tan_Wei")]
  [InlineData("Tan​Wei")] // zero-width space is not whitespace and not a letter
  [InlineData("Tan 😀")]
  [InlineData("Tan!")]
  [InlineData("a@b.com 91234567")]
  [InlineData("\ud800")] // a lone surrogate
  [InlineData("()")] // no letter at all
  [InlineData("..")]
  [InlineData("--")]
  [InlineData("@@")]
  [InlineData("' '")]
  [InlineData("\u0301\u0301")] // two combining marks
  public void Legal_name_rejects_bad_characters_and_lengths(string? raw)
  {
    PayNowLegalName.Normalize(raw).Should().BeNull();
  }

  // letters outside the BMP are two UTF-16 units but ONE character
  [Theory]
  [InlineData("\U00020BB7野家", "\U00020BB7野家")] // CJK extension B letter
  [InlineData("\U0001D4D0 \U0001D4D1", "\U0001D4D0 \U0001D4D1")] // mathematical script letters
  [InlineData("A\U0001E944", "A\U0001E944")] // letter + supplementary combining mark (Adlam)
  public void Legal_name_accepts_letters_and_marks_outside_the_bmp(string raw, string expected)
  {
    PayNowLegalName.Normalize(raw).Should().Be(expected);
  }

  [Theory]
  [InlineData("\U0001F600\U0001F600")] // emoji
  [InlineData("Tan \U0001F600")]
  [InlineData("\U0001E944\U0001E944")] // only supplementary marks, no letter
  [InlineData("\U00020BB7")] // one character is too short
  public void Legal_name_rejects_supplementary_symbols_and_short_or_letterless_names(string raw)
  {
    PayNowLegalName.Normalize(raw).Should().BeNull();
  }

  [Fact]
  public void Legal_name_length_counts_characters_not_utf16_units()
  {
    var han = char.ConvertFromUtf32(0x20BB7);
    PayNowLegalName.Normalize(string.Concat(Enumerable.Repeat(han, 140))).Should().NotBeNull();
    PayNowLegalName.Normalize(string.Concat(Enumerable.Repeat(han, 141))).Should().BeNull();
  }

  [Fact]
  public void Legal_name_length_is_two_to_one_forty_after_collapsing()
  {
    PayNowLegalName.Normalize(new string('a', 140)).Should().HaveLength(140);
    PayNowLegalName.Normalize(new string('a', 141)).Should().BeNull();
    // many spaces collapse first, so this is 5 chars, not 40
    PayNowLegalName.Normalize("Ab" + new string(' ', 36) + "Cd").Should().Be("Ab Cd");
    PayNowLegalName.Normalize(new string('a', 5000)).Should().BeNull();
  }

  // ---- staff view ----

  [Theory]
  [InlineData("Tan Wei Ming", "T** W** M**")]
  [InlineData("Lim", "L**")]
  [InlineData("  Tan   Wei ", "T** W**")]
  [InlineData("O'Brien-Smith, Jr.", "O** J**")]
  [InlineData("陈伟明", "陈**")]
  [InlineData("Ab", "A**")]
  [InlineData("", "")]
  [InlineData(null, "")]
  public void Staff_see_only_the_first_letter_of_each_word_of_the_name(string? name, string expected)
  {
    PiiMask.PayNowName(name).Should().Be(expected);
  }

  [Fact]
  public void Masked_name_does_not_leak_the_length_of_a_word()
  {
    PiiMask.PayNowName("Al Bartholomew").Should().Be("A** B**");
  }

  [Theory]
  [InlineData("+6591234567", "+65 ****4567")]
  [InlineData("+6581230000", "+65 ****0000")]
  [InlineData("garbage", "+65 ****")]
  [InlineData("12", "+65 ****")]
  [InlineData("", "+65 ****")]
  [InlineData(null, "+65 ****")]
  public void Staff_see_only_the_last_four_digits_of_the_phone(string? phone, string expected)
  {
    PiiMask.PayNowPhone(phone).Should().Be(expected);
  }

  [Fact]
  public void A_normalised_phone_masks_to_the_documented_shape()
  {
    PiiMask.PayNowPhone(PayNowPhone.Normalize("9123 4567")).Should().Be("+65 ****4567");
  }
}
