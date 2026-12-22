namespace DiamondApiManager.Infrastructure.Storage;

/// <summary>A data file could not be opened or replaced, even after several attempts. Nothing was changed.</summary>
public sealed class FileInUseException(string path, Exception inner)
    : IOException($"'{Path.GetFileName(path)}' could not be read or saved, usually because another program is using it. " +
                  $"Nothing was changed. Close the other program (or wait a moment) and try again. ({inner.Message})", inner);
