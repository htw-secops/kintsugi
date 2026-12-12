using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.BitLockerKeys.Queries;

/// <summary>One host's escrowed keys, current and superseded, for its host page.</summary>
public record GetHostBitLockerKeysQuery(Guid HostId) : IRequest<IReadOnlyList<BitLockerKeyDto>>;

public class GetHostBitLockerKeysQueryHandler : IRequestHandler<GetHostBitLockerKeysQuery, IReadOnlyList<BitLockerKeyDto>>
{
    private readonly IBitLockerKeyRepository _keys;

    public GetHostBitLockerKeysQueryHandler(IBitLockerKeyRepository keys) => _keys = keys;

    public async Task<IReadOnlyList<BitLockerKeyDto>> Handle(GetHostBitLockerKeysQuery request, CancellationToken cancellationToken) =>
        BitLockerKeyDto.Ordered(await _keys.GetForHostAsync(request.HostId, cancellationToken));
}

/// <summary>
/// The lookup (IP-1158): by key ID, which is what the person at a recovery screen can read out (its first 8 characters),
/// or by serial number or hostname. Removed hosts' keys are found too; that is what the lookup is for.
/// </summary>
public record FindBitLockerKeysQuery(string Search) : IRequest<IReadOnlyList<BitLockerKeyDto>>
{
    /// <summary>Shorter finds too much to be a lookup; the recovery screen shows 8.</summary>
    public const int MinSearchLength = 3;

    public const int MaxSearchLength = 128;

    /// <summary>A lookup, not an export: past this the search needs to be narrower.</summary>
    public const int MaxResults = 50;
}

public class FindBitLockerKeysQueryValidator : AbstractValidator<FindBitLockerKeysQuery>
{
    public FindBitLockerKeysQueryValidator()
    {
        RuleFor(x => x.Search).Must(s => (s?.Trim().Length ?? 0) >= FindBitLockerKeysQuery.MinSearchLength)
            .WithMessage($"Type at least {FindBitLockerKeysQuery.MinSearchLength} characters of a key ID, serial number or hostname.");
        RuleFor(x => x.Search).MaximumLength(FindBitLockerKeysQuery.MaxSearchLength);
    }
}

public class FindBitLockerKeysQueryHandler : IRequestHandler<FindBitLockerKeysQuery, IReadOnlyList<BitLockerKeyDto>>
{
    private readonly IBitLockerKeyRepository _keys;

    public FindBitLockerKeysQueryHandler(IBitLockerKeyRepository keys) => _keys = keys;

    public async Task<IReadOnlyList<BitLockerKeyDto>> Handle(FindBitLockerKeysQuery request, CancellationToken cancellationToken) =>
        BitLockerKeyDto.Ordered(await _keys.SearchAsync(request.Search.Trim(), FindBitLockerKeysQuery.MaxResults, cancellationToken));
}
