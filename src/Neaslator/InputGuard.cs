namespace Neaslator;

internal static class InputGuard
{
    public static bool ContainsDisallowedControlChars(string value, bool allowTabAndNewline = false)
    {
        foreach (char c in value)
        {
            if (allowTabAndNewline && c is '\t' or '\n' or '\r')
                continue;

            if (c < ' ' || c == '\x7f')
                return true;
        }

        return false;
    }
}
