using System.Security.Claims;
using Dispatch.Application;
using Dispatch.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace Dispatch.Adapters.Api;

// Writes ignore the client's disconnection on purpose: cancelling halfway through a commit would
// leave nobody knowing whether it happened. They are short, and repeating any of them is safe.
internal static class Endpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        routes.MapPut("/orders/{id:long}", PlaceOrderAsync)
            .WithTags("Orders")
            .WithSummary("Send an order")
            .WithDescription("The id is the idempotency key: 201 the first time, 200 if repeated, 409 if it belongs to another order or was cancelled.")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .For(Access.Store);

        routes.MapDelete("/orders/{id:long}", CancelOrderAsync)
            .WithTags("Orders")
            .WithSummary("Cancel an order")
            .WithDescription("Possible until the delivery, even with a courier on the way. Repeating it is safe. 409 if it was delivered.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .For(Access.Store);

        routes.MapGet("/couriers/{id:long}/offer", FindCurrentAsync)
            .WithTags("Offers")
            .WithSummary("What this courier has to do now")
            .WithDescription("An offer to answer or an accepted delivery. 204 if there is nothing, for instance because the order was cancelled.")
            .For(Access.Courier);

        routes.MapGet("/offers/{id:guid}", FindOfferAsync)
            .WithTags("Offers")
            .WithSummary("How an offer ended up")
            .WithDescription("For a courier who answered and lost the connection before hearing back.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .For(Access.Courier);

        MapOffer("/accept", "Accept an offer", AcceptAsync);
        MapOffer("/decline", "Decline an offer", DeclineAsync);
        routes.MapPost("/offers/{id:guid}/complete", CompleteAsync)
            .WithTags("Offers")
            .WithSummary("Report the delivery")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .For(Access.Courier);

        routes.MapPost("/comparisons", CompareAsync)
            .WithTags("Comparisons")
            .WithSummary("Compare greedy and matching")
            .WithDescription("Decides over the given travel times. Touches no real order or courier, so it needs no token.")
            .AllowAnonymous();

        void MapOffer(string action, string summary, Delegate handler) => routes
            .MapPost("/offers/{id:guid}" + action, handler)
            .WithTags("Offers")
            .WithSummary(summary)
            .WithDescription("Repeating it returns the same result. 410 after the deadline, 409 if the offer is in another state.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status410Gone)
            .For(Access.Courier);
    }

    private static void For(this RouteHandlerBuilder route, string policy) => route
        .RequireAuthorization(policy)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden);

    private static async Task<Results<Created<OrderResponse>, Ok<OrderResponse>, ValidationProblem, ProblemHttpResult>> PlaceOrderAsync(
        long id, OrderRequest request, ClaimsPrincipal user, OrderIntake intake, TimeProvider clock, ApiOptions options, HttpResponse response)
    {
        // Besides being nonsense, a date centuries away would overflow the seconds used by the matching.
        if ((request.FoodReadyAt - clock.GetUtcNow()).Duration() > options.MaxReadyDistance)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.FoodReadyAt)] = [$"Must be within {options.MaxReadyDistance.TotalHours} hours from now."],
            });
        }

        var store = new GeoPoint(request.Store.Latitude, request.Store.Longitude);
        AddOrderResult result = await intake
            .PlaceAsync(new Order(new OrderId(id), store, request.FoodReadyAt, user.Identity!.Name!), CancellationToken.None)
            .ConfigureAwait(false);
        var body = new OrderResponse(id, request.Store, request.FoodReadyAt);
        switch (result)
        {
            case AddOrderResult.Added:
                return TypedResults.Created($"/orders/{id}", body);
            case AddOrderResult.Duplicate:
                return TypedResults.Ok(body);
            case AddOrderResult.Conflict:
                return Problem(StatusCodes.Status409Conflict, "This id belongs to another order.");
            case AddOrderResult.Cancelled:
                return Problem(StatusCodes.Status409Conflict, "This order was cancelled. Send a new one with another id.");
            default:
                response.Headers.RetryAfter = "1";
                return Problem(
                    StatusCodes.Status503ServiceUnavailable,
                    result == AddOrderResult.Full ? "Too many open orders." : "This order is being saved right now.");
        }
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> CancelOrderAsync(
        long id, ClaimsPrincipal user, OfferService offers) => await offers
            .CancelOrderAsync(new OrderId(id), user.Identity!.Name!, CancellationToken.None)
            .ConfigureAwait(false) switch
        {
            CancelOutcome.Cancelled => TypedResults.NoContent(),
            CancelOutcome.NotFound => Problem(StatusCodes.Status404NotFound, "This store has no such order."),
            _ => Problem(StatusCodes.Status409Conflict, "The delivery is over."),
        };

    private static async Task<Results<Ok<CourierOfferResponse>, NoContent, ForbidHttpResult>> FindCurrentAsync(
        long id, ClaimsPrincipal user, OfferService offers, CancellationToken cancellationToken)
    {
        if (user.Id() != new CourierId(id))
        {
            return TypedResults.Forbid();
        }

        if (await offers.FindCurrentAsync(new CourierId(id), cancellationToken).ConfigureAwait(false) is not { } current)
        {
            return TypedResults.NoContent();
        }

        GeoPoint store = current.Order.Store;
        return TypedResults.Ok(new CourierOfferResponse(
            OfferResponse.From(current.Offer),
            new Position(store.Latitude, store.Longitude),
            current.Order.FoodReadyAt));
    }

    private static async Task<Results<Ok<OfferResponse>, ProblemHttpResult>> FindOfferAsync(
        Guid id, ClaimsPrincipal user, OfferService offers, CancellationToken cancellationToken) => ToHttp(await offers
            .FindAsync(new OfferId(id), user.Id(), cancellationToken)
            .ConfigureAwait(false));

    private static async Task<Results<Ok<OfferResponse>, ProblemHttpResult>> AcceptAsync(
        Guid id, AnswerRequest request, ClaimsPrincipal user, OfferService offers) => ToHttp(await offers
            .AcceptAsync(new OfferId(id), user.Id(), request.Version, CancellationToken.None)
            .ConfigureAwait(false));

    private static async Task<Results<Ok<OfferResponse>, ProblemHttpResult>> DeclineAsync(
        Guid id, AnswerRequest request, ClaimsPrincipal user, OfferService offers) => ToHttp(await offers
            .DeclineAsync(new OfferId(id), user.Id(), request.Version, CancellationToken.None)
            .ConfigureAwait(false));

    private static async Task<Results<Ok<OfferResponse>, ProblemHttpResult>> CompleteAsync(
        Guid id, ClaimsPrincipal user, OfferService offers) => ToHttp(await offers
            .CompleteAsync(new OfferId(id), user.Id(), CancellationToken.None)
            .ConfigureAwait(false));

    private static async Task<Ok<ComparisonResponse[]>> CompareAsync(
        ComparisonRequest request, PolicyComparison comparison, CancellationToken cancellationToken)
    {
        int[] travel = [.. request.TravelMinutes.SelectMany(row => row).Select(minutes => (int)Math.Round(minutes * 60))];
        TimeSpan[] ready = [.. request.Orders.Select(order => TimeSpan.FromSeconds(Math.Round(order.ReadyInMinutes * 60)))];
        IReadOnlyList<PolicyResult> results =
            await comparison.RunAsync(travel, ready, cancellationToken).ConfigureAwait(false);

        return TypedResults.Ok(results.Select(result => new ComparisonResponse(
            result.Policy,
            [.. result.CourierByOrder.Select((courier, order) => new AssignmentResponse(
                request.Orders[order].Name,
                courier == Assignment.None ? null : request.Couriers[courier]))],
            result.Summary.FoodWaitSeconds / 60.0,
            result.Summary.CourierWaitSeconds / 60.0)).ToArray());
    }

    private static Results<Ok<OfferResponse>, ProblemHttpResult> ToHttp(OfferResult result) => result.Outcome switch
    {
        OfferOutcome.Ok => TypedResults.Ok(OfferResponse.From(result.Offer)),
        OfferOutcome.Expired => Problem(StatusCodes.Status410Gone, "The answer came after the deadline."),
        OfferOutcome.NotFound => Problem(StatusCodes.Status404NotFound, "There is no such offer for this courier."),
        _ => Problem(StatusCodes.Status409Conflict, $"The offer is {result.Offer.Status}, version {result.Offer.Version}."),
    };

    private static ProblemHttpResult Problem(int status, string detail) =>
        TypedResults.Problem(detail, statusCode: status);
}
