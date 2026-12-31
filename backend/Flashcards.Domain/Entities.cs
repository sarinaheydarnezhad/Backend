namespace Flashcards.Domain;

public sealed class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string LearningAlgorithm { get; private set; } = "leitner";
    public string DisplayName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? NormalizedEmail { get; set; }
    public string? PasswordHash { get; set; }
    public string? PhoneNumber { get; set; }
    public string? VerifiedPhoneNumber { get; set; }
    public DateTimeOffset? PhoneVerifiedAtUtc { get; set; }
    public string? GoogleSubject { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? ArchivedAtUtc { get; set; }
    public ICollection<Deck> Decks { get; } = new List<Deck>();
    public UserSettings? Settings { get; set; }
    public ICollection<AuthSession> AuthSessions { get; } = new List<AuthSession>();
}

public sealed class AuthSession
{
    public bool OtpAuthenticated { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }
    public ICollection<RefreshToken> RefreshTokens { get; } = new List<RefreshToken>();
}

public sealed class OtpChallenge
{
    public string PhoneNumber { get; set; } = string.Empty;
    public Guid Id { get; set; }
    public string Purpose { get; set; } = string.Empty;
    public Guid? ActivationUserId { get; set; }
    public string CodeHash { get; set; } = string.Empty;
    public DateTimeOffset RequestedAtUtc { get; set; }
    public DateTimeOffset WindowStartedAtUtc { get; set; }
    public int RequestsInWindow { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public int Attempts { get; set; }
    public bool Delivered { get; set; }
    public DateTimeOffset? VerifiedAtUtc { get; set; }
    public string? ProofHash { get; set; }
    public DateTimeOffset? ProofExpiresAtUtc { get; set; }
    public DateTimeOffset? ConsumedAtUtc { get; set; }
}

public sealed class RefreshToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AuthSessionId { get; set; }
    public AuthSession AuthSession { get; set; } = null!;
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? ConsumedAtUtc { get; set; }
}

public sealed class Collection
{
    public byte[]? Image { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ParentId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string CollectionType { get; set; } = "Topic";
    public string Language { get; set; } = "it";
    public int SortOrder { get; set; }
}

public sealed class UserDeck
{
    public Guid UserId { get; set; }
    public Guid DeckId { get; set; }
    public Deck Deck { get; set; } = null!;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset? DeletedAtUtc { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

public sealed class Deck
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid? CollectionId { get; set; }
    public int SortOrder { get; set; }
    public bool RequiresPlus { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Language { get; set; } = "en";
    public string TextAlignment { get; set; } = "ltr";
    public string TypographySize { get; set; } = "medium";
    public string ReviewSystem { get; set; } = "leitner";
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? ArchivedAtUtc { get; set; }
    public long SyncVersion { get; set; }
    public ICollection<Card> Cards { get; } = new List<Card>();
}

public sealed class Card
{
    public string? Language { get; set; }
    public string? Level { get; set; }
    public string? SourceReference { get; set; }
    public byte[]? Image { get; set; }
    public string? ImageContentType { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DeckId { get; set; }
    public Deck Deck { get; set; } = null!;
    public string FrontText { get; set; } = string.Empty;
    public string? Article { get; set; }
    public string? Plural { get; set; }
    public string? Phonetic { get; set; }
    public string? Category { get; set; }
    public string Meaning { get; set; } = string.Empty;
    public string ExamplesJson { get; set; } = "[]";
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? ArchivedAtUtc { get; set; }
    public long SyncVersion { get; set; }
    public CardReviewState? ReviewState { get; set; }
}

public sealed class LibraryProgress
{
    public Guid UserId { get; set; }
    public Guid CardId { get; set; }
    public string StateJson { get; set; } = string.Empty;
}

public sealed class CardReviewState
{
    public Guid CardId { get; set; }
    public Card Card { get; set; } = null!;
    public int Box { get; set; } = 1;
    public string? SchedulerStateJson { get; set; }
    public DateOnly DueDate { get; set; }
    public DateTimeOffset? LastReviewedAtUtc { get; set; }
    public int ConsecutiveSuccesses { get; set; }
    public int TotalReviews { get; set; }
    public int TotalSuccesses { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public long SyncVersion { get; set; }
}

public sealed class ReviewEvent
{
    public string? ReviewCalendarJson { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid CardId { get; set; }
    public Card Card { get; set; } = null!;
    public Guid DeckId { get; set; }
    public Deck Deck { get; set; } = null!;
    public string? SchedulerJson { get; set; }
    public int PreviousBox { get; set; }
    public int NewBox { get; set; }
    public string Result { get; set; } = string.Empty;
    public DateTimeOffset ReviewedAtUtc { get; set; }
    public Guid? StudySessionId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

public sealed class UserSettings
{
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public string Theme { get; set; } = "system";
    public bool HapticsEnabled { get; set; } = true;
    public string Language { get; set; } = "en";
    public bool DailyReminderEnabled { get; set; }
    public TimeOnly? DailyReminderTime { get; set; }
    public string PreferredSpeechLanguage { get; set; } = "en";
    public string? PreferredSpeechAccent { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public long SyncVersion { get; set; }
}

public sealed class SyncHead
{
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public long Version { get; set; }
}

public sealed class SyncChange
{
    public Guid UserId { get; set; }
    public long Version { get; set; }
    public User User { get; set; } = null!;
    public Guid DeviceId { get; set; }
    public Guid ClientChangeId { get; set; }
    public DateTimeOffset ClientChangedAtUtc { get; set; }
    public DateTimeOffset ServerChangedAtUtc { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public string Operation { get; set; } = string.Empty;
    public long ExpectedVersion { get; set; }
    public string PayloadJson { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
}
