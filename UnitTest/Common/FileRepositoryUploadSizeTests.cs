using App.Modules.Common;
using FluentAssertions;

namespace UnitTest.Common;

public class FileRepositoryUploadSizeTests
{
  [Fact]
  public void Seekable_stream_reports_its_exact_length()
  {
    using var s = new MemoryStream(new byte[5702]);
    FileRepository.UploadSize(s).Should().Be(5702);
  }

  [Fact]
  public void Seekable_stream_reports_only_the_bytes_left_to_read()
  {
    using var s = new MemoryStream(new byte[100]);
    s.Position = 40;
    FileRepository.UploadSize(s).Should().Be(60);
  }

  [Fact]
  public void Empty_stream_reports_zero_not_unknown()
  {
    using var s = new MemoryStream();
    FileRepository.UploadSize(s).Should().Be(0);
  }

  [Fact]
  public void Non_seekable_stream_falls_back_to_unknown()
  {
    using var s = new NonSeekable();
    FileRepository.UploadSize(s).Should().Be(-1);
  }

  private sealed class NonSeekable : MemoryStream
  {
    public override bool CanSeek => false;
  }
}
