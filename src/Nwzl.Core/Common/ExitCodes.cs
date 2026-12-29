namespace Nwzl.Core.Common;

/// <summary>Semantic CLI exit codes so AI Agents and CI scripts can branch without parsing prose.</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int GenericError = 1;
    public const int Locked = 2;
    public const int AuthExpired = 3;
    public const int QuotaExhausted = 4;
    public const int PartialFailure = 5;
    public const int NetworkError = 6;
    public const int ConfigError = 10;
    public const int DependencyMissing = 11;
    public const int Interrupted = 130;
}
