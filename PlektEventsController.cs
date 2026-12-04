using System.Net.Mime;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Plekt;

/// <summary>
/// Lets a signed-in Jellyfin user's own Plekt read that user's recent playback events.
/// </summary>
[ApiController]
[Route("Plekt")]
[Authorize]
public sealed class PlektEventsController : ControllerBase
{
    private readonly IAuthorizationContext _authorizationContext;
    private readonly PlektEventFeed _eventFeed;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlektEventsController"/> class.
    /// </summary>
    /// <param name="authorizationContext">Jellyfin's request authorization context.</param>
    /// <param name="eventFeed">The per-user event feed.</param>
    public PlektEventsController(IAuthorizationContext authorizationContext, PlektEventFeed eventFeed)
    {
        _authorizationContext = authorizationContext;
        _eventFeed = eventFeed;
    }

    /// <summary>
    /// Gets the signed-in user's events newer than <paramref name="after"/>.
    /// </summary>
    /// <param name="after">The last sequence number the caller already has.</param>
    /// <param name="wait">How many seconds to wait for a new event when there is none yet (0 to 25).</param>
    /// <param name="cancellationToken">The request's cancellation token.</param>
    /// <returns>The caller's events.</returns>
    [HttpGet("Events")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> GetEvents(
        [FromQuery] long after = 0,
        [FromQuery] int wait = 0,
        CancellationToken cancellationToken = default)
    {
        var authorization = await _authorizationContext.GetAuthorizationInfo(Request).ConfigureAwait(false);
        if (!authorization.IsAuthenticated) return Unauthorized();

        // Only a real user session may read events, and only its own. API keys carry no user.
        if (authorization.IsApiKey || authorization.User is null || authorization.UserId == Guid.Empty)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var response = await _eventFeed.ReadAsync(authorization.UserId, after, wait, cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            Response.Headers.RetryAfter = "5";
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }

        return Content(PlektEventFeed.Serialize(response), MediaTypeNames.Application.Json);
    }
}
