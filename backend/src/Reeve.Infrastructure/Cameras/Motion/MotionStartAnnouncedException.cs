namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class MotionStartAnnouncedException(Exception inner)
    : Exception("The motion-started event reached the device-event feed; a later step of the opening failed.", inner);
