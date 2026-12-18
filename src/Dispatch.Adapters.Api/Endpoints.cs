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
            .WithDescription("The id is the idempotency key: 201 the first time, 200 if repeated, 409 if it belongs to another order.")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        routes.MapGet("/couriers/{id:long}/offer", FindOfferAsync)
            .WithTags("Offers")
            .WithSummary("What this courier has to do now")
            .WithDescription("An offer to answer or an accepted delivery. 204 if there is nothing.");

        MapOffer("/accept", "Accept an offer", AcceptAsync);
        MapOffer("/decline", "Decline an offer", DeclineAsync);
        routes.MapPost("/offers/{id:guid}/complete", CompleteAsync)
            .WithTags("Offers")
            .WithSummary("Report the delivery")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        routes.MapPost("/comparisons", CompareAsync)
            .WithTags("Comparisons")
            .WithSummary("Compare greedy and matching")
            .WithDescription("Decides over the given travel times. Touches no real order or courier.");

        void MapOffer(string action, string summary, Delegate handler) => routes
            .MapPost("/offers/{id:guid}" + action, handler)
            .WithTags("Offers")
            .WithSummary(summary)
            .WithDescription("Repeating it returns the same result. 410 after the deadline, 409 if the offer is in another state.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status410Gone);
    }

    private static async Task<Results<Created<OrderResponse>, Ok<OrderResponse>, ValidationProblem, ProblemHttpResult>> PlaceOrderAsync(
        long id, OrderRequest request, OrderIntake intake, TimeProvider clock, ApiOptions options, HttpResponse response)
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
            .PlaceAsync(new Order(new OrderId(id), store, request.FoodReadyAt), CancellationToken.None)
            .ConfigureAwait(false);
        var body = new OrderResponse(id, request.Store, request.FoodReadyAt);
        switch (result)
        {
            case AddOrderResult.Added:
                return TypedResults.Created($"/orders/{id}", body);
            case AddOrderResult.Duplicate:
                return TypedResults.Ok(body);
            case AddOrderResult.Conflict:
                return Problem(StatusCodes.Status409Conflict, "This id belongs to an order with other data.");
            default:
                response.Headers.RetryAfter = "1";
                return Problem(
                    StatusCodes.Status503ServiceUnavailable,
                    result == AddOrderResult.Full ? "Too many open orders." : "This order is being saved right now.");
        }
    }

    private static async Task<Results<Ok<CourierOfferResponse>, NoContent>> FindOfferAsync(
        long id, OfferService offers, CancellationToken cancellationToken)
    {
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

    private static async Task<Results<Ok<OfferResponse>, ProblemHttpResult>> AcceptAsync(
        Guid id, AnswerRequest request, OfferService offers) => ToHttp(await offers
            .AcceptAsync(new OfferId(id), new CourierId(request.CourierId), request.Version, CancellationToken.None)
            .ConfigureAwait(false));

    private static async Task<Results<Ok<OfferResponse>, ProblemHttpResult>> DeclineAsync(
        Guid id, AnswerRequest request, OfferService offers) => ToHttp(await offers
            .DeclineAsync(new OfferId(id), new CourierId(request.CourierId), request.Version, CancellationToken.None)
            .ConfigureAwait(false));

    private static async Task<Results<Ok<OfferResponse>, ProblemHttpResult>> CompleteAsync(
        Guid id, CompletionRequest request, OfferService offers) => ToHttp(await offers
            .CompleteAsync(new OfferId(id), new CourierId(request.CourierId), CancellationToken.None)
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
