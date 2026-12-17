using FluentValidation;
using MediatR;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SoftwareTitles.Queries.GetProhibitPreview;

/// <summary>What prohibiting one application from the Applications screen would do (IP-1265). The same plan the
/// <c>ProhibitApplicationCommand</c> acts on, so the dialog cannot promise what the POST then does not do.</summary>
public record GetProhibitPreviewQuery(string ApplicationName) : IRequest<ProhibitPreviewDto>;

public class GetProhibitPreviewQueryValidator : AbstractValidator<GetProhibitPreviewQuery>
{
    public GetProhibitPreviewQueryValidator()
    {
        RuleFor(q => q.ApplicationName).NotEmpty().MaximumLength(SoftwareTitle.MaxNameLength);
    }
}
