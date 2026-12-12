namespace DeskLink;

// Runs as the desktop user. The boot host treats even this private inbox as untrusted.
internal sealed class BootDelivery(BootProfile profile)
{
    internal const string FileName = "startup.bin";
    internal string Current { get; } = Path.Combine(profile.Root, FileName);
    private string Pending => Current + ".next";
    private string Previous => Current + ".bak";
    private bool activated, replaced;

    internal void Prepare(ReleaseProof proof, string path)
    {
        profile.CheckDirectory();
        if (!profile.Enabled || !profile.Exists) throw new InvalidDataException();
        File.Delete(Pending);
        using var input = File.OpenRead(path);
        using var output = new FileStream(Pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        output.Write(proof.Receipt);
        input.CopyTo(output);
        output.Flush(true);
        output.Position = 0;
        ReleaseProof.Read(output).VerifyClient(output);
    }

    internal void Activate()
    {
        profile.CheckDirectory();
        if (!profile.Enabled || !profile.Exists) throw new InvalidDataException();
        replaced = File.Exists(Current);
        if (replaced) File.Replace(Pending, Current, Previous);
        else File.Move(Pending, Current);
        activated = true;
    }

    internal void Restore()
    {
        if (!activated) return;
        if (replaced) File.Move(Previous, Current, true);
        else File.Delete(Current);
        activated = false;
    }

    internal void Clean()
    {
        try
        {
            File.Delete(Pending);
            if (activated) File.Delete(Previous);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
