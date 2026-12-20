namespace OrderTrackerBot.Application.Abstractions;

/// <summary>Why a picture was not worth sending to the vision model.</summary>
public enum ImageProblem { None, TooBlurry, TooDark }

/// <summary>The picture to send on (resized and recompressed when it was large) and the problem found, if any. The bytes are the original when it could not be decoded.</summary>
public readonly record struct PreparedImage(byte[] Bytes, string MimeType, ImageProblem Problem);

/// <summary>Checks a seller's picture before the paid vision call: rejects a blurry or dark one, shrinks an oversized one so the call is fast.</summary>
public interface IImagePreprocessor
{
    PreparedImage Prepare(byte[] bytes, string mimeType);
}
