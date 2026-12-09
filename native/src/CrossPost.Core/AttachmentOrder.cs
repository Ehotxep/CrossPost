namespace CrossPost.Core;

public static class AttachmentOrder
{
    public static int Destination(int source, int target, bool after)
    {
        var insertion = target + (after ? 1 : 0);
        return insertion > source ? insertion - 1 : insertion;
    }
}
