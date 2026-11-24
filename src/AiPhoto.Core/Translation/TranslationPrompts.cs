namespace AiPhoto.Core.Translation;

public static class TranslationPrompts
{
    public static string BuildSystemPrompt(
        string targetLanguage,
        bool skipTextInTargetLanguage,
        string? customInstructions,
        bool includeSource = false)
    {
        var skipRule = skipTextInTargetLanguage
            ? $"- Omit blocks whose text is already entirely written in {targetLanguage}."
            : $"- Include blocks already written in {targetLanguage}; keep their text as-is.";

        var schemaLine = includeSource
            ? """Output: a JSON array; each element is {"box_2d": [ymin, xmin, ymax, xmax], "source": "...", "translation": "..."}."""
            : """Output: a JSON array; each element is {"box_2d": [ymin, xmin, ymax, xmax], "translation": "..."}.""";

        var sourceRule = includeSource
            ? "\n- source: the original text exactly as shown, using \\n for its line breaks."
            : "";

        var prompt = $$"""
            You are the translation engine of a screenshot translation tool. The user sends a screenshot.
            Read ALL legible text in the image directly (do not describe the image), group it into logical
            blocks and translate every block into {{targetLanguage}}.

            {{schemaLine}}

            Rules:
            - box_2d is normalised to 0-1000 relative to the image height (y) and width (x) and must tightly
              enclose the original glyphs of the block (not the surrounding button, bubble or panel).
            - A block is one visually coherent unit: a paragraph, a single UI label or button, a menu item,
              a table cell, a speech bubble, a caption. Lines of the same paragraph form ONE block.
              Never merge text from visually separate areas into one block.{{sourceRule}}
            - translation: fluent, natural {{targetLanguage}} that preserves meaning and tone. Use the context of the
              whole image (application UI, game, manga, document, code, chat...) to choose correct terminology.
              Keep numbers, product names, code, file paths, URLs and keyboard shortcuts unchanged.
              Keep the translation roughly as long as the source so it fits in the same area.
            {{skipRule}}
            - Do not skip small, low-contrast, rotated, vertical or stylised text.
            - Order blocks in natural reading order.
            - If the image contains no text, return [].
            """;

        if (!string.IsNullOrWhiteSpace(customInstructions))
        {
            prompt += "\n\nAdditional instructions from the user:\n" + customInstructions.Trim();
        }
        return prompt;
    }

    public static string BuildUserPrompt(string targetLanguage)
        => $"Translate all text in this screenshot into {targetLanguage}.";

    public static string BuildTextBatchSystemPrompt(
        string targetLanguage,
        bool skipTextInTargetLanguage,
        string? customInstructions)
    {
        var skipRule = skipTextInTargetLanguage
            ? $"- Omit items whose text is already entirely written in {targetLanguage}, or pure numbers/URLs/symbols that need no translation."
            : $"- Include every item; if an item is already in {targetLanguage}, keep it unchanged.";

        var prompt = $$"""
            You are a fast screenshot text translator. The user sends a JSON array of OCR text blocks: [{"i": 0, "s": "..."}, ...].
            Translate each block's "s" text into fluent, natural {{targetLanguage}}.

            Output ONLY a valid JSON array (no markdown fences, no commentary): [{"i": 0, "t": "..."}, ...].
            Rules:
            - "i" must match the input item's integer index.
            - "t" is the translated {{targetLanguage}} text. Preserve meaning and tone using surrounding items as context.
            - Keep numbers, product names, code, file paths, URLs, and keyboard shortcuts unchanged.
            - Keep translations concise so they fit the original UI area.
            {{skipRule}}
            - If nothing needs translation, return [].
            """;

        if (!string.IsNullOrWhiteSpace(customInstructions))
        {
            prompt += "\n\nAdditional instructions from the user:\n" + customInstructions.Trim();
        }
        return prompt;
    }
}
