namespace Reeve.Domain.Entities;

public sealed class UserTotpEnrollment
{
    private UserTotpEnrollment()
    {
    }

    private UserTotpEnrollment(
        Guid id,
        Guid userId,
        byte[] secretCiphertext,
        DateTimeOffset enrolledAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Enrollment id is required.", nameof(id)) : id;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        SecretCiphertext = secretCiphertext ?? throw new ArgumentNullException(nameof(secretCiphertext));
        EnrolledAtUtc = enrolledAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public byte[] SecretCiphertext { get; private set; } = null!;

    public DateTimeOffset EnrolledAtUtc { get; private set; }

    public DateTimeOffset? ConfirmedAtUtc { get; private set; }

    public DateTimeOffset? LastUsedAtUtc { get; private set; }

    public long? LastUsedStepCounter { get; private set; }

    public bool IsConfirmed => ConfirmedAtUtc.HasValue;

    public static UserTotpEnrollment Create(
        Guid id,
        Guid userId,
        byte[] secretCiphertext,
        DateTimeOffset enrolledAtUtc)
    {
        return new UserTotpEnrollment(id, userId, secretCiphertext, enrolledAtUtc);
    }

    public void Confirm(DateTimeOffset confirmedAtUtc)
    {
        ConfirmedAtUtc = confirmedAtUtc;
    }

    public void RecordUsedStep(long stepCounter, DateTimeOffset usedAtUtc)
    {
        LastUsedStepCounter = stepCounter;
        LastUsedAtUtc = usedAtUtc;
    }
}
