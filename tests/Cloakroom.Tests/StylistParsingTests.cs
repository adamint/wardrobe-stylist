namespace Cloakroom.Tests;

public class StylistParsingTests
{
    [Theory]
    [InlineData("what size long-sleeve shirts from uniqlo?", "long sleeve shirt")]
    [InlineData("what size bike jersey should i get", "bike jersey")]
    [InlineData("my size in jerseys", "jersey")]
    [InlineData("which size for polos", "polo")]
    [InlineData("what size sweatpants", "sweatpants")]
    [InlineData("what size suit", "suit")]
    public void Size_questions_find_the_category(string text, string expected) =>
        Assert.Equal(expected, StylistService.CategoryIn(text));

    [Theory]
    [InlineData("find all blue shirts", "blue shirts")]
    [InlineData("show me my polos", "polos")]
    [InlineData("do you see any of my linen pants?", "linen pants")]
    [InlineData("search for every striped tie please", "striped tie")]
    [InlineData("find some long sleeve shirts", "long sleeve shirts")]
    [InlineData("show me all my overalls and allover prints", "overalls and allover prints")]
    public void Search_terms_drop_request_words_but_keep_garment_words(string text, string expected) =>
        Assert.Equal(expected, StylistService.SearchTerm(text));

    [Fact]
    public void Find_all_blue_shirts_matches_a_plain_blue_shirt()
    {
        var shirts = new[] { Wardrobe.Piece("blue shirt", "shirt", color: "blue"), Wardrobe.Piece("red shirt", "shirt", color: "red") }.AsQueryable();
        var found = GarmentService.Matching(shirts, StylistService.SearchTerm("find all blue shirts")).ToList();
        Assert.Equal("blue shirt", Assert.Single(found).Name);
    }

    [Theory]
    [InlineData("generate a mockup of how to wear this", "rate", false)]
    [InlineData("rate this outfit", "rate", true)]
    [InlineData("can you update my saved look", "date", false)]
    [InlineData("what should i wear on a date", "date", true)]
    [InlineData("bring my backpack", "pack", false)]
    [InlineData("help me packing for rome", "pack", true)]
    [InlineData("can you visualize it", "visualiz", true)]
    public void Request_words_match_whole_words_not_the_middle_of_others(string text, string term, bool expected) =>
        Assert.Equal(expected, StylistService.Mentions(text, term));

    [Theory]
    [InlineData("What should I wear to dinner tonight?", 0, StylistService.Intent.Outfit)]
    [InlineData("I'm going to dinner with friends, what should I wear?", 0, StylistService.Intent.Outfit)]
    [InlineData("show me an outfit for work", 0, StylistService.Intent.Outfit)]
    [InlineData("find me something to wear to a wedding", 0, StylistService.Intent.Outfit)]
    [InlineData("what should i wear shopping", 0, StylistService.Intent.Outfit)]
    [InlineData("what should I wear for travel tomorrow", 0, StylistService.Intent.Outfit)]
    [InlineData("what do you think I should wear tomorrow?", 0, StylistService.Intent.Outfit)]
    [InlineData("generate a mockup of a work outfit", 0, StylistService.Intent.Outfit)]
    [InlineData("I'm going to Lisbon next week, help me pack", 0, StylistService.Intent.Trip)]
    [InlineData("plan a trip to Rome", 0, StylistService.Intent.Trip)]
    [InlineData("what goes with my navy chinos", 0, StylistService.Intent.Style)]
    [InlineData("how to wear this", 1, StylistService.Intent.Style)]
    [InlineData("how should I style these shorts", 1, StylistService.Intent.Style)]
    [InlineData("make a mockup of this on me", 1, StylistService.Intent.Style)]
    [InlineData("rate this outfit", 3, StylistService.Intent.Rate)]
    [InlineData("is this outfit ok?", 3, StylistService.Intent.Rate)]
    [InlineData("what do you think of this?", 3, StylistService.Intent.Rate)]
    [InlineData("give me a rating", 3, StylistService.Intent.Rate)]
    [InlineData("compare these two", 2, StylistService.Intent.Compare)]
    [InlineData("which one is better for work?", 2, StylistService.Intent.Compare)]
    [InlineData("what am I missing?", 0, StylistService.Intent.Gaps)]
    [InlineData("do i have any linen shirts", 0, StylistService.Intent.Find)]
    [InlineData("what size uniqlo shirt should i get", 0, StylistService.Intent.Size)]
    [InlineData("why do navy and brown work together?", 0, StylistService.Intent.Open)]
    public void Messages_route_to_the_answer_they_ask_for(string text, int context, StylistService.Intent expected) =>
        Assert.Equal(expected, StylistService.Route(text, context));

    [Theory]
    [InlineData("something more relaxed", StylistService.Intent.Outfit)]
    [InlineData("and for work?", StylistService.Intent.Outfit)]
    [InlineData("show me something else", StylistService.Intent.Outfit)]
    [InlineData("why does that work?", StylistService.Intent.Open)]
    public void Follow_ups_to_looks_ask_for_more_looks(string text, StylistService.Intent expected)
    {
        Assert.Equal(expected, StylistService.Route(text, 0, afterLooks: true));
        Assert.Equal(StylistService.Intent.Open, StylistService.Route("something more relaxed", 0));
    }

    [Theory]
    [InlineData("dinner-party", "something more relaxed", "date")]
    [InlineData("social", "a bit dressier", "dinner-party")]
    [InlineData("social", "something more relaxed", "casual")]
    [InlineData("business", "dress it down a bit", "work")]
    [InlineData("casual", "a bit dressier", "date")]
    [InlineData("work", "something else", "work")]
    public void Refining_looks_steps_the_occasion(string previous, string text, string expected) =>
        Assert.Equal(expected, StylistService.Refine(previous, text));

    [Theory]
    [InlineData("what should I wear to trivia tonight", "social")]
    [InlineData("going to a birthday party saturday", "social")]
    [InlineData("drinks with friends after work", "social")]
    [InlineData("dinner party at Sam's", "dinner-party")]
    [InlineData("dinner with friends", "dinner-party")]
    public void Social_events_are_detected(string text, string expected) =>
        Assert.Equal(expected, StylistService.DetectOccasion(text));

    [Fact]
    public void The_last_looks_reply_gives_the_occasion_to_refine()
    {
        var conversation = new Conversation();
        conversation.Messages.Add(new ChatMessage { Role = "assistant", Text = "2 options", Cards = """[{"type":"looks","data":{"occasion":"dinner-party","looks":[]}}]""" });
        conversation.Messages.Add(new ChatMessage { Role = "user", Text = "something more relaxed" });
        Assert.Equal("dinner-party", StylistService.LastLooksOccasion(conversation));

        conversation.Messages.Add(new ChatMessage { Role = "assistant", Text = "Navy and grey are both quiet.", Cards = """[{"type":"garments","data":[]}]""" });
        Assert.Equal("dinner-party", StylistService.LastLooksOccasion(conversation));

        conversation.Messages.Add(new ChatMessage { Role = "assistant", Text = "Packing for Rome.", Cards = """[{"type":"trip-start","data":{}}]""" });
        Assert.Null(StylistService.LastLooksOccasion(conversation));
    }
}
