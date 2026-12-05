using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentOrchestrator;

// Local image generation (the Images page, MainWindow.ImageGen.cs) with stable-diffusion.cpp's sd-server.exe, installed into
// <data>\sd.cpp the way llama-server is. The curated recipes download from Hugging Face into <data>\image-models
// (HubLayout.Flat: root\<repo name>\<file>); a file two recipes share downloads once.

// One model file: the sd-cli flag that takes it, its repo and path in the repo, and its size (shown before the download;
// the download asks the hub for the real size).
// Local: a file of this kind (by name) in the user's models folder is used instead of downloading it, e.g. any Qwen3.5-9B GGUF.
// Flag --lora-model-dir: a LoRA. sd-server gets its folder, and the prompt it is sent (not the one shown or saved) gets <lora:<name>:LoraStrength>.
internal sealed record ImageFile(string Flag, string Repo, string Path, long Size, string Local = "");

// Family: a model file whose name matches it (the user's models folder) is this recipe's main model (Files[0]); the rest of
// its files come from the folder (ImageFile.Local) or download.
// Plain: a recipe with a turbo LoRA (Steps... are its numbers with it) has a "Turbo LoRA" switch; off, it runs without the LoRA with these.
internal sealed record ImageRecipe(string Id, string Name, string Note, ImageFile[] Files, int Steps, double Cfg, string Sampler, bool Negative, int Multiple, string Family,
    (int Steps, double Cfg, string Sampler, bool Negative)? Plain = null)
{
    public long TotalSize => Files.Sum(f => f.Size);

    // The recipe as run with its Turbo LoRA switch: off leaves the LoRA file out (not sent, not downloaded) and takes the plain numbers.
    public ImageRecipe Turbo(bool on) => on || Plain is not { } p ? this
        : this with { Files = [.. Files.Where(f => f.Flag != ImageGen.LoraFlag)], Steps = p.Steps, Cfg = p.Cfg, Sampler = p.Sampler, Negative = p.Negative, Plain = null };
}

// What one generation used: saved as the last-used settings (AppSettings.ImageGen, Seed -1 = random) and beside each
// picture as <name>.json (Seed then that picture's own seed). Aspect ("16:9", "2:3" after the swap, or "Custom") and the Width and
// Height boxes (CustomWidth/CustomHeight, 0 = empty) are the page's choices that made Width/Height. LongSide is from before the boxes.
internal sealed class ImageSettings
{
    public string RecipeId { get; set; } = ImageGen.Recipes[0].Id;
    public string Prompt { get; set; } = "";
    public string Negative { get; set; } = "";
    public string Aspect { get; set; } = "1:1";
    public int LongSide { get; set; } = 1024;
    public int Width { get; set; } = 1024;
    public int Height { get; set; } = 1024;
    public int CustomWidth { get; set; } // the Width box (0 = empty: the preset's recommended width)
    public int CustomHeight { get; set; }
    public bool SizeUnlocked { get; set; } // the lock beside the size boxes open: sizes go as typed, no ratio and no rounding to the model's multiple
    public int Steps { get; set; } = 8;
    public double Cfg { get; set; } = 1.0;
    public long Seed { get; set; } = -1;
    public string Sampler { get; set; } = ""; // "" = sd-cli's default for the model
    public string Scheduler { get; set; } = ""; // "" = sd-cli's default for the model (--scheduler)
    public int Batch { get; set; } = 1; // pictures per run, 1 to ImageGen.MaxBatch
    public bool LowVram { get; set; } = true; // one model on the GPU at a time: the text encoder, then the image model
    public double Strength { get; set; } = 0.75;
    public string InitImage { get; set; } = ""; // "" = text to image
    public string LocalModel { get; set; } = ""; // a main model from the user's models folder in place of the recipe's download
    public string RemoteModel { get; set; } = ""; // "" = local; an OpenRouter image model id otherwise
    public string RemoteProvider { get; set; } = ""; // comma-separated provider tags to pin, "" = OpenRouter chooses
    public string SharedModel { get; set; } = ""; // "" = not shared; a model id from the primary PC's /images/models otherwise (ImageShare.cs)
    public bool TurboLora { get; set; } = true; // the recipe's turbo LoRA used (ImageRecipe.Turbo); false for a recipe without one
    public double LoraStrength { get; set; } = 1; // the turbo LoRA's weight, sent as <lora:name:LoraStrength> (the page's 0.1-1.5)
    public List<LoraPick> Loras { get; set; } = []; // LoRAs on top of the turbo one, in order (at most ImageGen.MaxLoras): file names in the recipe's LoRA folder (ImageGen.LoraFolder)
}

// One LoRA slot on the Images page: a file name in the recipe's LoRA folder and its strength (the page's 0.1-1.5).
internal sealed record LoraPick(string File, double Strength = 0.8);

internal sealed record ImageProgress(int Step, int Steps, string Speed, bool Loading);

internal static class ImageGen
{
    public const int MaxBatch = 20; // the Images page's Images list and a shared run's cap (orchestrator.py's IMAGE_MAX_COUNT for the chat's)
    public static string RuntimeFolder => Path.Combine(AppSettings.DataRoot, "sd.cpp");
    public static string ServerPath => Path.Combine(RuntimeFolder, "sd-server.exe");
    public static string ModelsRoot => Path.Combine(AppSettings.DataRoot, "image-models");
    public static string ImagesFolder => Path.Combine(AppSettings.DataRoot, "images");
    public const string ReleaseUrl = "https://api.github.com/repos/leejet/stable-diffusion.cpp/releases/latest";

    // sd-cli --help's --sampling-method list
    // sd-cli --help's --scheduler list (normal is an alias of discrete)
    public static readonly string[] Schedulers = ["discrete", "karras", "exponential", "ays", "gits", "sgm_uniform", "simple", "smoothstep", "kl_optimal",
        "lcm", "bong_tangent", "beta", "logit_normal", "flux", "flux2"];
    public static readonly string[] Samplers = ["euler", "euler_a", "heun", "dpm2", "dpm++2s_a", "dpm++2m", "dpm++2mv2", "ipndm", "ipndm_v", "lcm",
        "ddim_trailing", "tcd", "res_multistep", "res_2s", "er_sde", "euler_cfg_pp", "euler_a_cfg_pp", "euler_ge", "dpm++2m_sde", "dpm++2m_sde_bt", "lms"];

    // Comfy-Org/z_image_turbo and Comfy-Org/flux2-klein were renamed; the hub redirects the old names, the downloader does not.
    public static readonly ImageRecipe[] Recipes =
    [
        new("z-image-turbo", "Z-Image Turbo", "Recommended · runs on 4-6 GB VRAM",
        [
            new("--diffusion-model", "leejet/Z-Image-Turbo-GGUF", "z_image_turbo-Q4_K.gguf", 3864250304),
            new("--vae", "Comfy-Org/Z-Image-Turbo", "split_files/vae/ae.safetensors", 335304388),
            new("--llm", "unsloth/Qwen3-4B-Instruct-2507-GGUF", "Qwen3-4B-Instruct-2507-Q4_K_M.gguf", 2497281120, Local: @"^qwen3-4b.*\.gguf$"),
            new(TaesdFlag, "madebyollin/taef1", "diffusion_pytorch_model.safetensors", 9848636),
        ], Steps: 8, Cfg: 1.0, Sampler: "", Negative: false, Multiple: 16, Family: @"z[-_ ]?image"),
        new("flux3-klein", "FLUX.3 Image Klein", "",
        [
            new("--diffusion-model", "leejet/flux-3-image-klein-GGUF", "flux3-image-klein-Q4_K.gguf", 3514023104),
            new("--vae", "Comfy-Org/Flux-2-Klein-4B", "split_files/vae/flux2-vae.safetensors", 336211292),
            new("--llm", "Qwen/Qwen3-VL-4B-Instruct-GGUF", "Qwen3VL-4B-Instruct-Q4_K_M.gguf", 2497281664, Local: @"^qwen3-?vl-4b.*\.gguf$"),
            new(TaesdFlag, "madebyollin/taef2", "taef2.safetensors", 10723524),
        ], Steps: 16, Cfg: 1.0, Sampler: "euler", Negative: false, Multiple: 16, Family: @"flux[-_.]?3"),
        new("flux2-klein-4b", "FLUX.2 Klein 4B", "",
        [
            new("--diffusion-model", "leejet/FLUX.2-klein-4B-GGUF", "flux-2-klein-4b-Q4_0.gguf", 2460378560),
            new("--vae", "Comfy-Org/Flux-2-Klein-4B", "split_files/vae/flux2-vae.safetensors", 336211292),
            new("--llm", "unsloth/Qwen3-4B-GGUF", "Qwen3-4B-Q4_K_M.gguf", 2497281312, Local: @"^qwen3-4b-(?!instruct).*\.gguf$"),
            new(TaesdFlag, "madebyollin/taef2", "taef2.safetensors", 10723524),
        ], Steps: 4, Cfg: 1.0, Sampler: "euler", Negative: false, Multiple: 16, Family: @"flux[-_.]?2[-_.]?klein[-_.]?4b"),
        new("qwen-image-2.1-omni", "Qwen-Image 2.1 Omni", "Turbo LoRA · 8 steps",
        [
            new("--diffusion-model", "chatrlabs/Qwen-Image-2.1-Uncensored-Omni-Quantized", "qwen-image-2.1-step90000-FP8-comfy.safetensors", 7116789419),
            new("--vae", "Comfy-Org/Qwen-Image-2.1", "vae/qwen_image_2.1_vae_bf16.safetensors", 675509688, Local: @"^qwen_image_2\.1_vae.*\.safetensors$"),
            new("--llm", "Qwen/Qwen3-VL-8B-Instruct-GGUF", "Qwen3VL-8B-Instruct-Q4_K_M.gguf", 5027784800, Local: @"^qwen3-?vl[-_]?8b.*\.(gguf|safetensors)$"),
            new(LoraFlag, "chatrlabs/Qwen-Image-2.1-Uncensored-Omni-LoRA-v0.1", "chatrlabs-omni-turbo-8step-fp32.safetensors", 671148320, Local: @"^chatrlabs-omni-turbo-8step.*\.safetensors$"),
            new(TaesdFlag, "madebyollin/taeqi2_1", "taeqi2_1.safetensors", 30591264),
        ], Steps: 8, Cfg: 1.0, Sampler: "euler", Negative: false, Multiple: 32, Family: @"qwen[-_ ]?image.*(omni|step90000)", Plain: (20, 4.0, "euler", false)),
        new("qwen-image-2.1", "Qwen-Image 2.1", "Large",
        [
            new("--diffusion-model", "leejet/Qwen-Image-2.1-GGUF", "qwen_image_2.1-Q4_K.gguf", 4197494816),
            new("--vae", "Comfy-Org/Qwen-Image-2.1", "vae/qwen_image_2.1_vae_bf16.safetensors", 675509688),
            new("--llm", "Qwen/Qwen3-VL-8B-Instruct-GGUF", "Qwen3VL-8B-Instruct-Q4_K_M.gguf", 5027784800, Local: @"^qwen3-?vl-8b.*\.gguf$"),
            new(TaesdFlag, "madebyollin/taeqi2_1", "taeqi2_1.safetensors", 30591264),
        ], Steps: 20, Cfg: 6.0, Sampler: "euler", Negative: false, Multiple: 32, Family: @"qwen[-_ ]?image(?!.*(omni|step90000|turbo))"),
        new("qwen-image-2.1-turbo", "Qwen-Image 2.1 Turbo", "8 steps",
        [
            new("--diffusion-model", "unsloth/Qwen-Image-2.1-Turbo-GGUF", "qwen-image-2.1-turbo-Q4_K_M.gguf", 4199565120),
            new("--vae", "Comfy-Org/Qwen-Image-2.1", "vae/qwen_image_2.1_vae_bf16.safetensors", 675509688),
            new("--llm", "Qwen/Qwen3-VL-8B-Instruct-GGUF", "Qwen3VL-8B-Instruct-Q4_K_M.gguf", 5027784800, Local: @"^qwen3-?vl-8b.*\.gguf$"),
            new(TaesdFlag, "madebyollin/taeqi2_1", "taeqi2_1.safetensors", 30591264),
        ], Steps: 8, Cfg: 1.0, Sampler: "euler", Negative: false, Multiple: 32, Family: @"qwen[-_ ]?image.*turbo"),
        new("moss-image-sft", "MOSS-Image SFT", "Turbo LoRA · 8 steps",
        [
            new("--diffusion-model", "leejet/MOSS-Image-SFT-GGUF", "MOSS-Image-SFT-Q4_K.gguf", 3327400800),
            new("--vae", "Comfy-Org/MOSS-Image", "vae/flux2-vae.safetensors", 336211292),
            new("--llm", "unsloth/Qwen3.5-9B-GGUF", "Qwen3.5-9B-Q4_K_M.gguf", 5680522464, Local: @"^qwen3\.5-9b.*\.gguf$"),
            new("--tokenizer", "OpenMOSS-Team/MOSS-Image-Base", "tokenizer/tokenizer.json", 19989325),
            new(LoraFlag, "DeVilDoNia/HaDeS-MOSS-Turbo", "HaDeS-MOSS-Turbo-8steps-v0.7.safetensors", 3564208, Local: @"^hades-moss-turbo-8steps-v0\.7.*\.safetensors$"), // v0.7 over sft-v1.0: softer, more natural
            new(TaesdFlag, "madebyollin/taef2", "taef2.safetensors", 10723524),
        ], Steps: 8, Cfg: 1.0, Sampler: "euler", Negative: false, Multiple: 16, Family: @"moss[-_ ]?image", Plain: (20, 3.0, "", true)),
        new("sdxl", "SDXL 1.0", "",
        [
            new("-m", "stabilityai/stable-diffusion-xl-base-1.0", "sd_xl_base_1.0.safetensors", 6938078334),
            new("--vae", "madebyollin/sdxl-vae-fp16-fix", "sdxl_vae.safetensors", 334641162),
            new(TaesdFlag, "madebyollin/taesdxl", "diffusion_pytorch_model.safetensors", 9793292),
        ], Steps: 30, Cfg: 7.0, Sampler: "", Negative: true, Multiple: 64, Family: @"sd_?xl"),
    ];

    public const string LoraFlag = "--lora-model-dir";
    public const int MaxLoras = 5; // the Images page's LoRA slots
    // An extra LoRA's trigger word by its file name's start: put at the front of the prompt it is sent (Args).
    public static readonly (string Prefix, string Trigger)[] LoraTriggers = [("MOSS-Image-NSFW-Uncensored-LoRA", "moss_xvstyle")];
    // The tiny autoencoder (TAESD, madebyollin's) matching the model's VAE: it only draws the step previews (--taesd-preview-only);
    // the full VAE still decodes the picture.
    public const string TaesdFlag = "--taesd";

    public static ImageRecipe Recipe(string id) => Recipes.FirstOrDefault(r => r.Id == id) ?? Recipes[0];

    // The recipe whose Family a model file or repo name matches; null for a family AO doesn't know.
    public static ImageRecipe? FamilyOf(string name) => Recipes.FirstOrDefault(r => Regex.IsMatch(name, r.Family, RegexOptions.IgnoreCase));

    // The recipes as shipped; Recipes holds each with the user's quant (AppSettings.ImageQuants) as its main file.
    public static readonly ImageRecipe[] Defaults = [.. Recipes];

    // Another quant of a recipe's main model (null = the shipped one). Its text encoder, VAE... stay: one copy serves every quant.
    public static void SetQuant(string id, ImageFile? main)
    {
        var i = Array.FindIndex(Defaults, r => r.Id == id);
        if (i >= 0)
            Recipes[i] = main is null || main.Path == Defaults[i].Files[0].Path ? Defaults[i]
                : Defaults[i] with { Files = [Defaults[i].Files[0] with { Path = main.Path, Size = main.Size }, .. Defaults[i].Files[1..]] };
    }

    // The quants in the main model's folder of its repo (the hub's tree listing): its model files, not its parts, smallest first.
    public static List<ImageFile> Quants(ImageRecipe shipped, string treeJson) => Quants(shipped.Files[0], treeJson);

    // The same for one file of a recipe (its text encoder's quants): each is that file with another path and size.
    public static List<ImageFile> Quants(ImageFile main, string treeJson)
    {
        using var tree = JsonDocument.Parse(treeJson);
        var found = tree.RootElement.EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "file" && e.GetProperty("path").GetString() is { } p &&
                (p.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)) &&
                !Regex.IsMatch(System.IO.Path.GetFileName(p), Part, RegexOptions.IgnoreCase))
            .Select(e => main with { Path = e.GetProperty("path").GetString()!, Size = e.GetProperty("size").GetInt64() }).ToList();
        if (!found.Any(f => f.Path == main.Path))
            found.Add(main);
        return [.. found.OrderBy(f => f.Size)];
    }

    // A quant's short name: Q4_K, Q8_0, BF16, FP8... from the file name, else the file name.
    public static string QuantName(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var m = Regex.Match(name, @"(?i)(?:^|[-_.])(u?d?-?i?q\d(?:_[a-z0-9]+)*|bf16|fp?16|fp?32|fp8(?:[-_][a-z0-9]+)*)$");
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : name;
    }

    // The chat's Image Gen model (AppSettings.ChatImage), in the page's order: the primary PC's, OpenRouter's, else this PC's. Recipe:
    // what it paints with (a primary PC's "local:<file>" by the file's family; null for OpenRouter); Name: what the model and the
    // user are told. Null when nothing is chosen or the recipe is unknown.
    public static (ImageRecipe? Recipe, string Name)? ChatModel(ImageSettings c)
    {
        if (c.SharedModel.Length > 0)
        {
            var file = c.SharedModel.StartsWith("local:", StringComparison.Ordinal) ? c.SharedModel[6..] : null;
            var recipe = file is null ? Recipes.FirstOrDefault(r => r.Id == c.SharedModel)
                : FamilyOf(file);
            return recipe is null ? null : (recipe, file is null ? recipe.Name : $"{file} · {recipe.Name}");
        }
        if (c.RemoteModel.Length > 0)
            return (null, c.RemoteModel);
        return Recipes.FirstOrDefault(r => r.Id == c.RecipeId) is { } own ? (own, c.LocalModel.Length > 0 ? System.IO.Path.GetFileName(c.LocalModel) : own.Name) : null;
    }

    // The request's "image_gen" for the chat's pick; null when it resolves to no model. keepBoth: AppSettings.ImageKeepBoth.
    public static LauncherLogic.ImageGenRequest? ChatRequest(ImageSettings c, bool keepBoth)
    {
        if (ChatModel(c) is not var (recipe, name))
            return null;
        var run = ChatRun(c, recipe, "", null, 0, false);
        return new(name, recipe?.Id ?? "", run.Width, run.Height, recipe?.Negative == true, c.SharedModel.Length == 0 && c.RemoteModel.Length == 0 && !keepBoth);
    }

    // One generate_image call as the page would run it: the chat's model and size (the Width/Height boxes over the aspect's recommended
    // size, rounded to the model's multiple unless unlocked), the recipe's steps (steps > 0: the chip's, 1-100), guidance and sampler, one picture, no start image.
    // seed null: a random one, chosen here so the reply reports it. OpenRouter keeps what it reads only (as the page records it).
    // start (generate_image's image, this PC's models only): that picture and strength, at its pixel size rounded to the model's multiple
    // (unlocked or not: the model needs it; the caller scales the picture back). c is never changed: the user's settings stay as they are.
    public static ImageSettings ChatRun(ImageSettings c, ImageRecipe? recipe, string prompt, string? negative, long? seed, bool lowVram, int steps = 0,
        (string Image, double Strength, int Width, int Height)? start = null)
    {
        var multiple = recipe?.Multiple ?? 16;
        var ratio = c.Aspect.Length > 0 && Presets.Any(p => p.Ratio.Length > 0 && (p.Ratio == c.Aspect || Flip(p.Ratio) == c.Aspect));
        var (rw, rh) = ratio ? Size(c.Aspect, RecommendedLongSide, multiple) : (c.Width, c.Height);
        var step = c.SizeUnlocked ? 1 : multiple;
        var remote = c.SharedModel.Length == 0 && c.RemoteModel.Length > 0;
        var run = new ImageSettings
        {
            RecipeId = c.SharedModel.Length > 0 ? c.SharedModel : recipe?.Id ?? Recipes[0].Id, LocalModel = c.SharedModel.Length > 0 || remote ? "" : c.LocalModel,
            SharedModel = c.SharedModel, RemoteModel = c.SharedModel.Length > 0 ? "" : c.RemoteModel, RemoteProvider = remote ? c.RemoteProvider : "",
            Prompt = prompt.Trim(), Negative = recipe is { Negative: true } && !remote ? (negative ?? "").Trim() : "",
            Aspect = c.Aspect, CustomWidth = c.CustomWidth, CustomHeight = c.CustomHeight, SizeUnlocked = c.SizeUnlocked,
            Width = Math.Clamp(Pick(c.CustomWidth, rw, step), 64, 4096), Height = Math.Clamp(Pick(c.CustomHeight, rh, step), 64, 4096),
            Steps = remote ? 0 : steps > 0 ? Math.Min(steps, 100) : recipe?.Steps ?? 8, Cfg = remote ? 0 : recipe?.Cfg ?? 1, Sampler = remote ? "" : recipe?.Sampler ?? "", Scheduler = "",
            Seed = seed is >= 0 ? seed.Value : Random.Shared.Next(), Batch = 1, LowVram = lowVram, Strength = remote ? 0 : 0.75, InitImage = "",
        };
        if (start is var (image, strength, width, height))
        {
            // A big start picture (a phone photo) paints at about the chat's own size (at least 1 MP), keeping its shape and
            // within 4096 a side; PaintAsync scales the result back to the picture's exact size.
            var fit = Math.Min(1, Math.Min(Math.Sqrt(Math.Max((double)run.Width * run.Height, 1 << 20) / ((double)width * height)),
                4096.0 / Math.Max(width, height)));
            (run.InitImage, run.Strength) = (image, strength);
            (run.Width, run.Height) = (Math.Clamp(Pick((int)Math.Round(width * fit), 0, multiple), 64, 4096),
                Math.Clamp(Pick((int)Math.Round(height * fit), 0, multiple), 64, 4096));
        }
        return run;
    }

    // The reply's one line: the model's memory of the picture it made (seed -1: OpenRouter, which takes none). file: where it was
    // saved, so the model can use it (put it in a page, copy it into a project); "" leaves it out.
    public static string ChatResult(string model, ImageSettings run, int width, int height, string file = "")
    {
        static string Line(string t) => string.Join(' ', t.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return $"Image generated and shown to the user. Model: {model}. Size: {width}x{height}." + (run.Seed >= 0 ? $" Seed: {run.Seed}." : "") +
            (file.Length > 0 ? $" Saved: {file}." : "") +
            $" Prompt: {Line(run.Prompt)}" + (run.Negative.Trim().Length > 0 ? $" Negative: {Line(run.Negative)}" : "");
    }

    // What a reply that is exactly one ChatResult line shows (/image's saved reply): "model · size · seed n"; null for any other text,
    // such as a model that echoes the line and goes on (the line is one line, so the match ends at the text's end).
    // Several pictures in one reply: one such line each, every line a picture's (else null).
    public static string? ResultCaption(string text) =>
        text.Split('\n').Select(OneCaption).ToList() is var captions && captions.All(c => c is not null) ? string.Join("\n", captions) : null;

    private static string? OneCaption(string text) =>
        Regex.Match(text,@"\AImage generated and shown to the user\. Model: (.+?)\. Size: (\d+x\d+)\.(?: Seed: (\d+)\.)?(?: Saved: [^\r\n]+?\.)? Prompt: [^\r\n]*\z") is { Success: true } m
            ? $"{m.Groups[1].Value} · {m.Groups[2].Value}" + (m.Groups[3].Success ? $" · seed {m.Groups[3].Value}" : "") : null;

    // The user's next message after a picture (`last`, then cleared), for the model only: the picture's line before the text and
    // the picture in its images (text only with Vision off). Neither when the user attached a photo: an edit asked without the extra.
    // The note's start: orchestrator.py's PICTURE_NOTE strips it (to "]" and a blank line) before it scans the user's words. Change both together.
    const string NotePrefix = "[Your last picture: ";
    public static (string Text, List<string> Images) TakeLastPicture(ref (string File, string Line)? last, string text, List<string> images, bool vision)
    {
        var picture = last;
        last = null;
        return picture is not var (file, line) || images.Count > 0 ? (text, images) : ($"{NotePrefix}{line}]\n\n{text}", vision ? [file] : []);
    }

    public static string LocalPath(string root, ImageFile file) => Path.Combine(root, file.Repo.Split('/')[^1], file.Path.Replace('/', Path.DirectorySeparatorChar));

    // Width and height for an aspect ("16:9") and long side, each rounded to the nearest multiple (at least one multiple).
    public static (int Width, int Height) Size(string aspect, int longSide, int multiple)
    {
        var (a, b) = Parts(aspect);
        int Round(double x) => Math.Max(multiple, (int)Math.Round(x / multiple, MidpointRounding.AwayFromZero) * multiple);
        return a >= b ? (Round(longSide), Round(longSide * b / a)) : (Round(longSide * a / b), Round(longSide));
    }

    private static (double A, double B) Parts(string ratio)
    {
        var parts = ratio.Split(':');
        return (double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    // A typed width or height (0 = the box is empty: the recommended one), rounded to the nearest multiple and kept to 64-4096.
    public static int Pick(int typed, int recommended, int multiple) =>
        typed <= 0 ? recommended : Math.Clamp((int)Math.Round((double)typed / multiple, MidpointRounding.AwayFromZero) * multiple, 64, 4096);

    // The Aspect ratio presets, Custom first. The swap button shows them flipped ("Photo (2:3)"): that is how 4:5 and the portraits are picked.
    public static readonly (string Name, string Ratio)[] Presets =
        [("Custom", ""), ("Square", "1:1"), ("", "5:4"), ("Photo", "3:2"), ("Landscape", "4:3"), ("Widescreen", "16:9"), ("Ultrawide", "21:9")];
    public const int RecommendedLongSide = 1024; // a preset's recommended size, the grey text in the empty Width and Height boxes
    public static readonly int[] SizeChoices = Enumerable.Range(0, 29).Select(i => 256 + 64 * i).ToArray(); // the boxes' lists: 256-2048

    public static string Flip(string ratio) => ratio.Length == 0 ? "" : string.Join(':', ratio.Split(':').Reverse());

    public static string PresetLabel((string Name, string Ratio) preset, bool flipped)
    {
        var ratio = flipped ? Flip(preset.Ratio) : preset.Ratio;
        return ratio.Length == 0 ? preset.Name : preset.Name.Length == 0 ? ratio : $"{preset.Name} ({ratio})";
    }

    // With a ratio chosen, the other box follows: from a width the height (fromWidth), else the width, rounded and kept like a typed one.
    public static int Linked(int value, string ratio, bool fromWidth, int multiple)
    {
        var (a, b) = Parts(ratio);
        return Pick(Math.Max(1, (int)Math.Round(value * (fromWidth ? b / a : a / b))), 0, multiple);
    }

    // Whether a width and height are the ratio, give or take the rounding to the multiple (a 21:9 height of 4096 whose width stops at 4096 is not).
    public static bool Matches(int width, int height, string ratio, int multiple)
    {
        var (a, b) = Parts(ratio);
        return Math.Abs(width * b - height * a) <= (a + b) * multiple / 2;
    }

    // OpenRouter is sent an aspect_ratio, not a size: the nearest of the ones it takes.
    public static readonly string[] RemoteAspects = ["1:1", "2:3", "3:2", "3:4", "4:3", "4:5", "5:4", "9:16", "16:9", "21:9"];

    public static string RemoteAspect(int width, int height) =>
        RemoteAspects.MinBy(r => Parts(r) is var (a, b) ? Math.Abs(Math.Log((double)width / height) - Math.Log(a / b)) : 0)!;

    // An image model in the user's models folder: its recipe and path. Chat GGUFs and an image model's parts (VAE, text
    // encoder, LoRA...) are not listed; a file found twice (a hub snapshot's copies) is listed once.
    internal sealed record LocalModel(ImageRecipe Recipe, string Path);
    private const string Part = @"vae|text[-_]?encoder|mmproj|tokenizer|lora|controlnet|clip|t5xxl|upscal";

    // ponytail: walks the whole folder on each page open; cache by folder timestamp if a huge folder makes that slow.
    // Several folders (the image models folder and the hub's Save to): one inside another lists its files once.
    public static (List<LocalModel> Models, List<string> Files) ScanFolder(params string[] folders)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 8 };
        var files = folders.Where(f => f.Length > 0 && Directory.Exists(f)).SelectMany(f => Directory.EnumerateFiles(f, "*", options))
            .Where(f => f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var models = new List<LocalModel>();
        var seen = new HashSet<(string, long)>();
        foreach (var file in files)
        {
            var name = System.IO.Path.GetFileName(file);
            if (Regex.IsMatch(name, Part, RegexOptions.IgnoreCase) || FamilyOf(name) is not { } recipe)
                continue;
            if (seen.Add((name.ToLowerInvariant(), new FileInfo(file).Length)))
                models.Add(new(recipe, file));
        }
        return ([.. models.OrderBy(m => Array.IndexOf(Recipes, m.Recipe)).ThenBy(m => System.IO.Path.GetFileName(m.Path), StringComparer.OrdinalIgnoreCase)], files);
    }

    // Where each of the recipe's files is: the local main model; a file in the models folder that can be it (Choices), the one
    // picked on the Images page (picks: flag -> path) when it is one of them, else the first; else the download.
    public static List<string> Paths(ImageRecipe recipe, string localModel, IReadOnlyList<string> folderFiles, string modelsRoot, IReadOnlyDictionary<string, string>? picks = null) =>
        [.. recipe.Files.Select((f, i) => i == 0 && localModel.Length > 0 ? localModel
            : Choices(f, localModel, folderFiles) is [var first, ..] choices
                ? picks?.GetValueOrDefault(f.Flag) is { } pick && choices.Contains(pick, StringComparer.OrdinalIgnoreCase) ? pick : first
            : LocalPath(modelsRoot, f))];

    // The files in the models folder that can be one of a recipe's parts: by its Local pattern anywhere, or by its own file name
    // beside the main model (a hub download's <Save to>\<model>\ holds the model and its parts). Those nearest the main model first.
    public static List<string> Choices(ImageFile file, string localModel, IReadOnlyList<string> folderFiles)
    {
        var dir = localModel.Length > 0 ? System.IO.Path.GetDirectoryName(localModel) : null;
        bool Own(string p) => dir is not null && string.Equals(System.IO.Path.GetDirectoryName(p), dir, StringComparison.OrdinalIgnoreCase);
        var own = System.IO.Path.GetFileName(file.Path);
        return [.. folderFiles.Where(p => System.IO.Path.GetFileName(p) is var n && !Regex.IsMatch(n, "mmproj", RegexOptions.IgnoreCase) &&
                (file.Local.Length > 0 && Regex.IsMatch(n, file.Local, RegexOptions.IgnoreCase) || Own(p) && string.Equals(n, own, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(Near)];
        // how many folders deep a file's path shares the main model's (its own folder most, a comfy-style sibling vae folder next)
        int Near(string p) => dir is null ? 0 : System.IO.Path.GetDirectoryName(p)!.Split('\\').Zip(dir.Split('\\')).TakeWhile(x => string.Equals(x.First, x.Second, StringComparison.OrdinalIgnoreCase)).Count();
    }

    // A model downloaded with its parts from the hub: <Save to>\<model>\<file> (the model's repo name names its folder).
    public static string ModelFolderPath(string root, string modelRepo, ImageFile file) =>
        Path.Combine(root, modelRepo.Split('/')[^1], System.IO.Path.GetFileName(file.Path));

    // The Images page's scan: the given folders and the image models folder (where the hub saves with the cache layout, and
    // where the recipes' parts download), less the recipes' own downloads, which the picker lists as the recipe.
    public static (List<LocalModel> Models, List<string> Files) ScanImages(string modelsRoot, params string[] folders)
    {
        var (models, files) = ScanFolder([.. folders, modelsRoot]);
        return ([.. models.Where(m => !Recipes.Any(r => string.Equals(m.Path, LocalPath(modelsRoot, r.Files[0]), StringComparison.OrdinalIgnoreCase)))], files);
    }

    // The Images page's model rows from the scanned files: Recipe set (Own) holds the files that are that recipe's own model in
    // another quant or format (its quant list's extra entries); every other model is one row by its name (quant stripped), its
    // files its quants. A file's model: its name less the quant or precision and what follows, separators ignored.
    internal sealed record LocalGroup(string Name, ImageRecipe Recipe, bool Own, List<LocalModel> Files);
    private static readonly Regex QuantToken = new(@"(?i)(?:^|[-_.\s])(u?d?-?i?q\d(?:_[a-z0-9]+)*|bf16|fp?16|fp?32|fp8(?:[-_]e[45]m[23](?:fn)?)?)(?=$|[-_.\s])");

    public static string ModelStem(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var m = QuantToken.Match(name);
        return (m.Success && m.Index > 0 ? name[..m.Index] : name).TrimEnd('-', '_', '.', ' ');
    }

    // A local file's quant entry label: the quant or precision token (QuantName's ending, else anywhere in the name; "FP8-COMFY"
    // reads "FP8"), else QuantName's, else the file name.
    public static string QuantLabel(string path)
    {
        var (name, q) = (System.IO.Path.GetFileNameWithoutExtension(path), QuantName(path));
        return QuantToken.Match(q != name ? q : name) is { Success: true } m ? m.Groups[1].Value.ToUpperInvariant() : q != name ? q : System.IO.Path.GetFileName(path);
    }

    // The Images page's model list: every recipe (its Own files are its quant list's local entries), then the other models (Key:
    // the recipe id or the group's name). PickAt: the row of a saved pick and the file it runs ("" = the recipe's repo quant): the
    // row holding that file, else the recipe's row (-1: none). QuantEntries: a row's quant list, the repo's quants (a recipe row's
    // only) then its files on this PC, less one a repo quant stands for (its download or a file of its name, which the recipe runs).
    internal sealed record ModelRow(string Key, ImageRecipe Recipe, bool IsRecipe, List<LocalModel> Files);

    public static List<ModelRow> ModelRows(IReadOnlyList<ImageRecipe> recipes, IEnumerable<LocalModel> locals)
    {
        var groups = GroupLocal(recipes, locals);
        return [.. recipes.Select(r => new ModelRow(r.Id, r, true, [.. groups.Where(g => g.Own && g.Recipe == r).SelectMany(g => g.Files)])),
            .. groups.Where(g => !g.Own).Select(g => new ModelRow(g.Name, g.Recipe, false, g.Files))];
    }

    public static (int Row, string Pick) PickAt(IReadOnlyList<ModelRow> rows, string recipeId, string local)
    {
        var at = local.Length == 0 ? -1 : rows.ToList().FindIndex(r => r.Files.Any(f => string.Equals(f.Path, local, StringComparison.OrdinalIgnoreCase)));
        return at >= 0 ? (at, rows[at].Files.First(f => string.Equals(f.Path, local, StringComparison.OrdinalIgnoreCase)).Path)
            : (rows.ToList().FindIndex(r => r.IsRecipe && r.Key == recipeId), "");
    }

    public static List<(ImageFile? Repo, string Local)> QuantEntries(ModelRow row, IReadOnlyList<ImageFile> repo) =>
    [
        .. (row.IsRecipe ? repo : []).Select(q => ((ImageFile?)q, "")),
        .. row.Files.Where(f => !row.IsRecipe || !repo.Any(q => string.Equals(System.IO.Path.GetFileName(q.Path), System.IO.Path.GetFileName(f.Path), StringComparison.OrdinalIgnoreCase)))
            .Select(f => ((ImageFile?)null, f.Path)),
    ];

    public static List<LocalGroup> GroupLocal(IReadOnlyList<ImageRecipe> recipes, IEnumerable<LocalModel> locals)
    {
        static string Key(string s) => Regex.Replace(s, @"[-_.\s]", "").ToLowerInvariant();
        var groups = new List<LocalGroup>();
        foreach (var m in locals)
        {
            var stem = ModelStem(m.Path);
            var known = recipes.Contains(m.Recipe);
            var own = known && Key(stem) == Key(ModelStem((Defaults.FirstOrDefault(d => d.Id == m.Recipe.Id) ?? m.Recipe).Files[0].Path));
            var name = own ? m.Recipe.Name : stem;
            if (known && !own && Regex.Match(m.Recipe.Name, m.Recipe.Family, RegexOptions.IgnoreCase) is { Success: true } brand &&
                Regex.Match(stem, m.Recipe.Family, RegexOptions.IgnoreCase) is { Success: true, Index: 0 } at)
                name = (brand.Value + " " + Regex.Replace(stem[at.Length..], @"[-_\s]+", " ").Trim()).Trim();
            if (!own && recipes.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
                name = stem; // never a second row named as a recipe
            var group = groups.FirstOrDefault(g => g.Own == own && g.Recipe == m.Recipe && string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
            if (group is null)
                groups.Add(group = new(name, m.Recipe, own, []));
            group.Files.Add(m);
        }
        return groups;
    }

    // An image model's download into its own folder, root\<model repo name>\ (ModelFolderPath): the model, the chosen text
    // encoder, the LoRA if any and the recipe's other parts (VAE, preview, MOSS's tokenizer), less those this PC has. A part is
    // here when that folder has it, the scanned files hold one of its name that Paths would use (Choices), or the Images page
    // downloaded it (LocalPath under modelsRoot); the model only in its own folder. null: the recipe needs a text encoder and
    // none is chosen or here for this model.
    public static List<(string Repo, HubDownloadFile File, string Target)>? HubPlan(ImageRecipe recipe, ImageFile model, ImageFile? encoder, ImageFile? lora,
        string root, IReadOnlyList<string> scanned, string modelsRoot)
    {
        string Target(ImageFile f) => ModelFolderPath(root, model.Repo, f);
        var own = Target(model);
        bool Found(ImageFile f, bool anyName) => File.Exists(Target(f)) || File.Exists(LocalPath(modelsRoot, f)) ||
            Choices(f, own, scanned).Any(p => anyName || string.Equals(System.IO.Path.GetFileName(p), System.IO.Path.GetFileName(f.Path), StringComparison.OrdinalIgnoreCase));
        if (encoder is null && recipe.Files.FirstOrDefault(f => f.Flag == "--llm") is { } llm && !Found(llm, anyName: true))
            return null;
        var parts = new[] { encoder, lora }.OfType<ImageFile>().Concat(recipe.Files.Skip(1).Where(f => f.Flag is not "--llm" and not LoraFlag))
            .Where(f => !Found(f, anyName: false));
        return [.. (File.Exists(own) ? parts : parts.Prepend(model)).Select(f => (f.Repo, new HubDownloadFile(f.Path, f.Size), Target(f)))];
    }

    // The Turbo LoRA switch flipped to on: steps, guidance and sampler that are the other side's defaults follow it; edited ones stay.
    public static (int Steps, double Cfg, string Sampler) TurboFlip(ImageRecipe recipe, bool on, int steps, double cfg, string sampler)
    {
        var (from, to) = (recipe.Turbo(!on), recipe.Turbo(on));
        return (steps == from.Steps ? to.Steps : steps, cfg == from.Cfg ? to.Cfg : cfg, sampler == from.Sampler ? to.Sampler : sampler);
    }

    // The recipe's files that are neither in the models folder nor downloaded yet (root: where downloads go).
    public static List<ImageFile> Missing(ImageRecipe recipe, string local, IReadOnlyList<string> folderFiles, string root)
    {
        var paths = Paths(recipe, local, folderFiles, root);
        return [.. recipe.Files.Where((f, i) => paths[i] == LocalPath(root, f) && !HubDownloader.IsDownloaded(root, HubLayout.Flat, f.Repo, f.Path))];
    }

    // The recipe's LoRA folder: where its turbo LoRA is (as Paths finds it with the switch on), whatever the switch; null without one.
    public static string? LoraFolder(ImageRecipe recipe, string localModel, IReadOnlyList<string> folderFiles, string modelsRoot, IReadOnlyDictionary<string, string>? picks = null)
    {
        var full = Recipes.FirstOrDefault(r => r.Id == recipe.Id) ?? recipe; // the Turbo(false) variant has no LoRA file
        var at = Array.FindIndex(full.Files, f => f.Flag == LoraFlag);
        return at < 0 ? null : Path.GetDirectoryName(Paths(full, localModel, folderFiles, modelsRoot, picks)[at]);
    }

    // loraDir: the recipe's LoRA folder (LoraFolder), for the picked LoRAs when the recipe runs without its own LoRA file (Turbo off).
    public static List<string> Args(ImageRecipe recipe, ImageSettings s, IReadOnlyList<string> paths, string output, string? loraDir = null)
    {
        var args = new List<string>();
        var prompt = s.Prompt;
        static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        void Tag(string name, double strength)
        {
            // a dropped picture's prompt may carry it already, perhaps at another weight
            if (!Regex.IsMatch(prompt, $@"<lora:{Regex.Escape(name)}(:[^>]*)?>", RegexOptions.IgnoreCase))
                prompt += $" <lora:{name}:{F(strength)}>";
        }
        foreach (var (file, path) in recipe.Files.Zip(paths))
            if (file.Flag == LoraFlag)
            {
                args.AddRange([file.Flag, loraDir = Path.GetDirectoryName(path)!]);
                Tag(Path.GetFileNameWithoutExtension(path), s.LoraStrength);
            }
            else if (file.Flag == TaesdFlag)
                args.AddRange([file.Flag, path, "--taesd-preview-only"]);
            else
                args.AddRange([file.Flag, path]);
        // the picked LoRAs, in order: a file name only (never out of the folder), one that is gone left out, a second pick of a name
        // skipped by Tag; each known trigger once, at the prompt's start in the picks' order
        var triggers = new List<string>();
        foreach (var pick in s.Loras.Take(MaxLoras))
        {
            var file = Path.GetFileName(pick.File);
            if (file.Length == 0 || loraDir is null || !File.Exists(Path.Combine(loraDir, file)))
                continue;
            if (!args.Contains(LoraFlag))
                args.AddRange([LoraFlag, loraDir]);
            Tag(Path.GetFileNameWithoutExtension(file), pick.Strength);
            if (LoraTriggers.FirstOrDefault(t => file.StartsWith(t.Prefix, StringComparison.OrdinalIgnoreCase)).Trigger is { } trigger &&
                !prompt.Contains(trigger, StringComparison.OrdinalIgnoreCase) && !triggers.Contains(trigger))
                triggers.Add(trigger);
        }
        if (triggers.Count > 0)
            prompt = string.Join(", ", triggers.Append(prompt));
        args.AddRange(["-p", prompt]);
        if (recipe.Negative && s.Negative.Trim().Length > 0)
            args.AddRange(["-n", s.Negative]);
        args.AddRange(["--cfg-scale", F(s.Cfg), "--steps", s.Steps.ToString(), "-W", s.Width.ToString(), "-H", s.Height.ToString(), "-s", s.Seed.ToString()]);
        if (s.Batch > 1)
            args.AddRange(["-b", s.Batch.ToString()]);
        if (s.Sampler.Length > 0)
            args.AddRange(["--sampling-method", s.Sampler]);
        if (s.Scheduler.Length > 0)
            args.AddRange(["--scheduler", s.Scheduler]);
        if (s.LowVram)
            args.AddRange(["--offload-to-cpu", "--vae-tiling"]);
        if (s.InitImage.Length > 0)
            args.AddRange(["-i", s.InitImage, "--strength", F(s.Strength)]);
        args.AddRange(["-o", output]);
        return args;
    }

    // sd-server (kept running between generations): Args split into what it starts with (the model files, Low VRAM: a change
    // restarts it) and one generation's /sdcpp/v1/img_gen body. Each generation flag takes a value; the rest are the context.
    private static readonly Regex LoraTag = new(@"\s*<lora:([^:>]+)(?::([^>]*))?>");
    private static readonly string[] GenerationFlags = ["-p", "-n", "--cfg-scale", "--steps", "-W", "-H", "-s", "-b", "--sampling-method", "--scheduler", "-i", "--strength", "-o"];

    public static (List<string> Context, JsonObject Request) ServerArgs(ImageRecipe recipe, ImageSettings s, IReadOnlyList<string> paths, string? loraFolder = null)
    {
        var args = Args(recipe, s, paths, "", loraFolder);
        var (context, gen) = (new List<string>(), new Dictionary<string, string>());
        for (var i = 0; i < args.Count; i++)
            if (GenerationFlags.Contains(args[i]))
                gen[args[i]] = args[++i];
            else
                context.Add(args[i]);
        string? G(string flag) => gen.GetValueOrDefault(flag);
        var sample = new JsonObject { ["sample_steps"] = int.Parse(gen["--steps"]), ["guidance"] = new JsonObject { ["txt_cfg"] = double.Parse(gen["--cfg-scale"], CultureInfo.InvariantCulture) } };
        if (G("--sampling-method") is { } sampler)
            sample["sample_method"] = sampler;
        if (G("--scheduler") is { } scheduler)
            sample["scheduler"] = scheduler;
        // sd-server ignores <lora:name:weight> in the prompt: each tag leaves the prompt and goes in "lora" by its file name in the
        // LoRA folder (the recipe's own file, else <name>.safetensors or <name>.gguf there); a tag for a LoRA that isn't there is dropped, as sd-cli did.
        var loraDir = context.IndexOf(LoraFlag) is var at and >= 0 ? context[at + 1] : null;
        var loras = new JsonArray();
        var prompt = LoraTag.Replace(gen["-p"], m =>
        {
            var name = m.Groups[1].Value;
            var file = recipe.Files.Zip(paths).Where(f => f.First.Flag == LoraFlag).Select(f => Path.GetFileName(f.Second))
                .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? (loraDir is null ? null : new[] { ".safetensors", ".gguf" }.Select(e => name + e).FirstOrDefault(f => File.Exists(Path.Combine(loraDir, f))));
            if (file is not null)
                loras.Add(new JsonObject { ["path"] = file, ["multiplier"] = double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : 1 });
            return "";
        }).Trim();
        var request = new JsonObject
        {
            ["prompt"] = prompt, ["negative_prompt"] = G("-n") ?? "", ["width"] = int.Parse(gen["-W"]), ["height"] = int.Parse(gen["-H"]),
            ["seed"] = long.Parse(gen["-s"]), ["batch_count"] = int.Parse(G("-b") ?? "1"), ["sample_params"] = sample,
            // a preview each step: the tiny autoencoder's, else the latent's colours projected (blurry, nearly free)
            ["preview"] = context.Contains(TaesdFlag) ? "tae" : "proj", ["preview_interval"] = 1,
        };
        if (loras.Count > 0)
            request["lora"] = loras;
        if (G("--strength") is { } strength) // the start image itself goes as base64 "init_image" (MainWindow reads the file)
            request["strength"] = double.Parse(strength, CultureInfo.InvariantCulture);
        return (context, request);
    }

    // A job from GET /sdcpp/v1/jobs/<id>: its sampling step (speed from the stage's time per step), or Loading while the server
    // just started loads the weights (the first step reads them in); null for the other stages (VAE decode, encoding).
    public static ImageProgress? JobProgress(JsonNode? job, bool fresh)
    {
        if (job?["progress"] is not { } p || (string?)p["stage"] != "sampling" || p["total"]?.GetValue<int>() is not { } total)
            return (string?)job?["status"] == "queued" && fresh ? new(0, 1, "", true) : null;
        var done = p["completed"]?.GetValue<int>() ?? 0;
        if (done == 0)
            return new(0, total, "", fresh);
        var perStep = (p["stage_elapsed_ms"]?.GetValue<double>() ?? 0) / 1000 / done;
        return new(done, total, perStep >= 1 || perStep <= 0 ? $"{perStep:0.00} s/it" : $"{1 / perStep:0.00} it/s", false);
    }

    // A job's latest step preview (GET /sdcpp/v1/jobs/<id>): its pass and step, which tell a new frame from the one shown, and its PNG.
    public static (int Pass, int Step, byte[] Png)? JobPreview(JsonNode? job)
    {
        if (job?["preview"] is not JsonObject p || (string?)p["b64_json"] is not { Length: > 0 } png)
            return null;
        try { return ((int?)p["pass"] ?? 0, (int?)p["step"] ?? 0, Convert.FromBase64String(png)); }
        catch (FormatException) { return null; }
    }

    // The log lines from line number since on, of the last lines kept (lines) of total lines so far: one generation's own.
    public static string TailSince(IReadOnlyCollection<string> lines, long total, long since) =>
        string.Join("\n", lines.Skip((int)Math.Clamp(since - (total - lines.Count), 0, lines.Count)));

    // The release's Windows build for this machine: NVIDIA → the CUDA zip and its matching cudart zip, else Vulkan, else CPU.
    public static LauncherLogic.LlamaAssets PickAssets(string releaseJson, bool nvidia)
    {
        using var doc = JsonDocument.Parse(releaseJson);
        var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
        var assets = doc.RootElement.GetProperty("assets").EnumerateArray()
            .Select(a => (Name: a.GetProperty("name").GetString() ?? "", Url: a.GetProperty("browser_download_url").GetString() ?? "")).ToList();
        string? Find(string pattern) => assets.FirstOrDefault(a => Regex.IsMatch(a.Name, pattern, RegexOptions.IgnoreCase)).Url;
        if (nvidia)
            foreach (var cuda in assets.Select(a => Regex.Match(a.Name, @"^sd-.*-bin-win-cuda(\d+)-x64\.zip$", RegexOptions.IgnoreCase)).Where(m => m.Success)
                         .OrderByDescending(m => int.Parse(m.Groups[1].Value)))
                if (Find($@"^cudart-sd-bin-win-cu{cuda.Groups[1].Value}-x64\.zip$") is { } cudart)
                    return new(tag, $"CUDA {cuda.Groups[1].Value}", [Find("^" + Regex.Escape(cuda.Value) + "$")!, cudart]);
        foreach (var (kind, flavour) in new[] { ("vulkan", "Vulkan"), ("cpu", "CPU") })
            if (Find($@"^sd-.*-bin-win-{kind}-x64\.zip$") is { } url)
                return new(tag, flavour, [url]);
        throw new InvalidOperationException($"stable-diffusion.cpp release {tag} has no Windows x64 build.");
    }

    // sd-cli's -o for a generation and where each picture ends up: <stamp>-<seed>.png; sd-cli writes a batch as
    // <base>_0.png … <base>_{n-1}.png (no %d in -o), each with seed + index, renamed to <stamp>-<seed + index>.png.
    public static (string Output, List<(string Written, string Final, long Seed)> Files) OutputNames(string folder, DateTime now, long seed, int batch)
    {
        var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var output = Path.Combine(folder, $"{stamp}-{seed}.png");
        var files = Enumerable.Range(0, batch).Select(i => (
            batch == 1 ? output : Path.Combine(folder, $"{stamp}-{seed}_{i}.png"),
            Path.Combine(folder, $"{stamp}-{seed + i}.png"), seed + i)).ToList();
        return (output, files);
    }

    // A picture deleted for good: its bytes overwritten with zeros, then renamed to a random name and removed, so neither the Recycle
    // Bin nor an undelete tool brings it (or its file name) back.
    // ponytail: one zero pass; an SSD can keep old copies of blocks (wear levelling) that only full-disk encryption (BitLocker) hides.
    public static void Shred(string path)
    {
        Overwrite(path);
        var hidden = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid().ToString("N"));
        File.Move(path, hidden);
        File.Delete(hidden);
    }

    private static void Overwrite(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        var zeros = new byte[64 * 1024];
        for (var left = file.Length; left > 0; left -= zeros.Length)
            file.Write(zeros, 0, (int)Math.Min(zeros.Length, left));
        file.Flush(flushToDisk: true);
    }

    internal static void ImageGenSelfTest()
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException($"Image generation self-test: {what}");
        }
        var shredDir = Directory.CreateTempSubdirectory("ao-shred-").FullName;
        try
        {
            var victim = Path.Combine(shredDir, "secret.png");
            File.WriteAllBytes(victim, [.. Enumerable.Range(0, 200_000).Select(i => (byte)(i % 251 + 1))]);
            Overwrite(victim);
            Check(File.ReadAllBytes(victim) is { Length: 200_000 } wiped && wiped.All(b => b == 0), "Shred: every byte overwritten before the delete");
            Shred(victim);
            Check(Directory.GetFileSystemEntries(shredDir).Length == 0, "Shred: the file is gone, renamed copy and all");
        }
        finally { Directory.Delete(shredDir, recursive: true); }
        var root = @"C:\m";
        var z = Recipe("z-image-turbo");
        var sdxl = Recipe("sdxl");
        // The chat's Image Gen: the model resolved, the run as the page would make it, the request field and the reply line.
        Check(FamilyOf("leejet/Qwen-Image-2.1-GGUF")?.Id == "qwen-image-2.1" && FamilyOf("unsloth/Qwen-Image-2.1-Turbo-GGUF") is { Id: "qwen-image-2.1-turbo", Steps: 8, Cfg: 1.0 } && FamilyOf("qwen-image-2.1-turbo-Q4_K_M.gguf")?.Id == "qwen-image-2.1-turbo" &&
            FamilyOf("z_image_turbo-Q8_0.gguf")?.Id == "z-image-turbo" && FamilyOf("unsloth/Gemma-4-E4B-GGUF") is null,
            "families: a Qwen-Image 2.1 Turbo is not run as the plain recipe (20 steps, CFG 6); an unknown repo has none");
        Check(ChatModel(new()) is ({ Id: "z-image-turbo" }, "Z-Image Turbo") && ChatModel(new() { RecipeId = "nope" }) is null && ChatRequest(new() { RecipeId = "nope" }, false) is null,
            "Image Gen: a recipe resolves, an unknown one does not");
        var unchosen = new AppSettings().ChatImage;
        Check(ChatModel(unchosen) is null && ChatRequest(unchosen, false) is null &&
            !JsonNode.Parse(LauncherLogic.BuildChatRequest("implementer", [new("user", "x")], new(false, false, [], ImageGen: ChatRequest(unchosen, false))))!.AsObject().ContainsKey("image_gen"),
            "Image Gen: no model is chosen at first, so the request carries no image_gen (and nothing downloads unasked)");
        var chatRun = ChatRun(new(), z, " a cat\n", "blurry", 42, true);
        Check(chatRun is { RecipeId: "z-image-turbo", Prompt: "a cat", Negative: "", Width: 1024, Height: 1024, Steps: 8, Cfg: 1.0, Sampler: "", Seed: 42, Batch: 1, LowVram: true, InitImage: "", SharedModel: "", RemoteModel: "" },
            "Image Gen: the default run");
        var wide = ChatRun(new() { RecipeId = "sdxl", Aspect = "16:9", LocalModel = @"C:\m\my_sdxl.safetensors" }, sdxl, "p", "blurry", null, false);
        Check(wide is { Width: 1024, Height: 576, Steps: 30, Cfg: 7.0, Negative: "blurry", LocalModel: @"C:\m\my_sdxl.safetensors", Seed: >= 0 },
            "Image Gen: the aspect's size, the recipe's numbers, a negative it reads, a random seed");
        Check(ChatRun(new() { Aspect = "Custom", CustomWidth = 1000, CustomHeight = 700 }, sdxl, "p", null, 1, false) is { Width: 1024, Height: 704 } &&
            ChatRun(new() { Aspect = "Custom", CustomWidth = 1000, CustomHeight = 700, SizeUnlocked = true }, sdxl, "p", null, 1, false) is { Width: 1000, Height: 700 },
            "Image Gen: typed sizes round to the multiple unless unlocked");
        Check(ChatRun(new(), sdxl, "p", null, 1, false, 12) is { Steps: 12 } && ChatRun(new(), sdxl, "p", null, 1, false, 500) is { Steps: 100 } &&
            ChatRun(new() { RemoteModel = "x/y" }, null, "p", null, 1, false, 12) is { Steps: 0 }, "Image Gen: the chip's steps over the recipe's (not for OpenRouter)");
        // generate_image's image: the start picture's size rounded to the model's multiple (32 here, unlocked too), the user's own settings
        // otherwise, and the user's chat image settings untouched
        var mine = new ImageSettings { RecipeId = "qwen-image-2.1-omni", Aspect = "16:9", SizeUnlocked = true, LocalModel = @"C:\m\omni.gguf" };
        var before = JsonSerializer.Serialize(mine);
        Check(ChatRun(mine, Recipe("qwen-image-2.1-omni"), "p", null, 7, true, 12, (@"C:\in\photo.jpg", 0.4, 1000, 750)) is
            { Width: 992, Height: 736, InitImage: @"C:\in\photo.jpg", Strength: 0.4, Steps: 12, Cfg: 1.0, Sampler: "euler", LocalModel: @"C:\m\omni.gguf", Seed: 7, LowVram: true } &&
            JsonSerializer.Serialize(mine) == before && ChatRun(mine, Recipe("qwen-image-2.1-omni"), "p", null, 7, true) is { Width: 1024, Height: 576, InitImage: "" },
            "Image Gen: a start picture paints at its own size, rounded to the model's multiple; the chat's settings stay unchanged");
        // a 24 MP camera photo and an 8000x2000 panorama: painted near 1 MP with their own shape, never stretched
        Check(new[] { (6000, 4000), (8000, 2000) }.All(s => ChatRun(mine, Recipe("qwen-image-2.1-omni"), "p", null, 7, true, 12, ("x.jpg", 0.75, s.Item1, s.Item2)) is var r &&
            r.Width * r.Height <= 1_200_000 && Math.Abs((double)r.Width / r.Height / ((double)s.Item1 / s.Item2) - 1) < 0.04),
            "Image Gen: a big start picture paints near 1 MP, keeping its shape");
        var shared = new ImageSettings { SharedModel = "local:z_image_turbo-Q8_0.gguf" };
        Check(ChatModel(shared) is ({ Id: "z-image-turbo" }, "z_image_turbo-Q8_0.gguf · Z-Image Turbo") &&
            ChatRun(shared, z, "p", null, 1, false) is { RecipeId: "local:z_image_turbo-Q8_0.gguf", LocalModel: "", SharedModel: "local:z_image_turbo-Q8_0.gguf" } &&
            ChatRequest(shared, false) is { Style: "z-image-turbo", UnloadChat: false } && ChatModel(new() { SharedModel = "local:unknown.gguf" }) is null,
            "Image Gen: a primary PC's model resolves by its file, is painted there and needs no unload here");
        var remote = new ImageSettings { RemoteModel = "google/x-image", RemoteProvider = "a" };
        Check(ChatModel(remote) is (null, "google/x-image") && ChatRun(remote, null, "p", "n", 3, false) is { RemoteModel: "google/x-image", RemoteProvider: "a", Negative: "", Steps: 0, Sampler: "" } &&
            ChatRequest(remote, false) is { Style: "", Negative: false, UnloadChat: false }, "Image Gen: an OpenRouter model");
        Check(ChatRequest(new() { RecipeId = "sdxl" }, false) is { Model: "SDXL 1.0", Style: "sdxl", Width: 1024, Height: 1024, Negative: true, UnloadChat: true } &&
            ChatRequest(new(), true) is { UnloadChat: false }, "Image Gen: the request for this PC's model unloads the chat model unless both stay loaded");
        Check(ChatResult("SDXL 1.0", wide, 1024, 576) is var line && line.StartsWith("Image generated and shown to the user. Model: SDXL 1.0. Size: 1024x576. Seed: ") &&
            line.EndsWith(" Prompt: p Negative: blurry") && ChatResult("m", chatRun, 1, 1) == "Image generated and shown to the user. Model: m. Size: 1x1. Seed: 42. Prompt: a cat" &&
            !ChatResult("m", new() { Seed = -1, Prompt = "two\nlines" }, 1, 1).Contains("Seed") && ChatResult("m", new() { Seed = -1, Prompt = "two\nlines" }, 1, 1).EndsWith("Prompt: two lines") &&
            ResultCaption(line) == "SDXL 1.0 · 1024x576 · seed " + wide.Seed && ResultCaption(ChatResult("m", new() { Seed = -1, Prompt = "p" }, 1, 1)) == "m · 1x1" && ResultCaption("Hello") is null &&
            ResultCaption(line + "\nIt is a nice picture.") is null && ResultCaption(line + "\n") is null,
            "Image Gen: the reply line and its caption");
        Check(ChatResult("m", chatRun, 1, 1, @"C:\Users\u\AppData\Roaming\Agent Orchestrator\images\20261125-100414-42.png") is var saved &&
            saved == @"Image generated and shown to the user. Model: m. Size: 1x1. Seed: 42. Saved: C:\Users\u\AppData\Roaming\Agent Orchestrator\images\20261125-100414-42.png. Prompt: a cat" &&
            ResultCaption(saved) == "m · 1x1 · seed 42", "Image Gen: the reply line tells the model where the picture was saved");
        Check(ResultCaption(saved + "\n" + line) == "m · 1x1 · seed 42\nSDXL 1.0 · 1024x576 · seed " + wide.Seed && ResultCaption(saved + "\nPicture 2 of 2 was not made: x") is null,
            "Image Gen: several pictures' lines are a picture reply; a failure line is shown");
        (string, string)? last = (@"C:\g\p.png", "L");
        Check(TakeLastPicture(ref last, "bluer", [], true) is ("[Your last picture: L]\n\nbluer", [@"C:\g\p.png"]) && last is null &&
            TakeLastPicture(ref last, "again", [], true) is ("again", []) &&
            (last = (@"C:\g\p.png", "L")) is not null && TakeLastPicture(ref last, "x", [], false) is ("[Your last picture: L]\n\nx", []) &&
            (last = (@"C:\g\p.png", "L")) is not null && TakeLastPicture(ref last, "edit", [@"C:\a.jpg"], true) is ("edit", [@"C:\a.jpg"]) && last is null,
            "Image Gen: the next message carries the last picture once (text only without vision), not with the user's own photo");
        var s = new ImageSettings { Prompt = "a cat", Negative = "blurry", Width = 512, Height = 512, Steps = 4, Cfg = 1, Seed = 42, LowVram = false };
        Check(string.Join(" ", Args(z, s, Paths(z, "", [], root), @"C:\o\x.png")) ==
            @"--diffusion-model C:\m\Z-Image-Turbo-GGUF\z_image_turbo-Q4_K.gguf --vae C:\m\Z-Image-Turbo\split_files\vae\ae.safetensors " +
            @"--llm C:\m\Qwen3-4B-Instruct-2507-GGUF\Qwen3-4B-Instruct-2507-Q4_K_M.gguf --taesd C:\m\taef1\diffusion_pytorch_model.safetensors --taesd-preview-only -p a cat --cfg-scale 1 --steps 4 -W 512 -H 512 -s 42 -o C:\o\x.png",
            "Z-Image args (no negative prompt for a recipe without one)");
        s.LowVram = true;
        s.InitImage = @"C:\in.png";
        s.Strength = 0.6;
        s.Batch = 2;
        s.Sampler = "euler";
        Check(Args(z, new() { Prompt = "p", Scheduler = "karras" }, Paths(z, "", [], root), "o.png") is var withScheduler &&
            withScheduler[withScheduler.IndexOf("--scheduler") + 1] == "karras" && !Args(z, new() { Prompt = "p" }, Paths(z, "", [], root), "o.png").Contains("--scheduler"),
            "the scheduler goes as --scheduler, and only when chosen");
        s.Cfg = 7.5;
        Check(string.Join(" ", Args(sdxl, s, Paths(sdxl, "", [], root), "o.png")) ==
            @"-m C:\m\stable-diffusion-xl-base-1.0\sd_xl_base_1.0.safetensors --vae C:\m\sdxl-vae-fp16-fix\sdxl_vae.safetensors " +
            @"--taesd C:\m\taesdxl\diffusion_pytorch_model.safetensors --taesd-preview-only -p a cat -n blurry " +
            @"--cfg-scale 7.5 --steps 4 -W 512 -H 512 -s 42 -b 2 --sampling-method euler --offload-to-cpu --vae-tiling -i C:\in.png --strength 0.6 -o o.png",
            "SDXL args with negative prompt, Low VRAM, init image");
        s.Negative = "  ";
        Check(!Args(sdxl, s, Paths(sdxl, "", [], root), "o.png").Contains("-n"), "a blank negative prompt is left out");
        var omni = Recipe("qwen-image-2.1-omni");
        var omniRun = new ImageSettings { Prompt = "a cat", Steps = 8, Cfg = 1, Seed = 42, Width = 1024, Height = 1024, LowVram = false };
        Check(string.Join(" ", Args(omni, omniRun, Paths(omni, "", [], root), "o.png")) ==
            @"--diffusion-model C:\m\Qwen-Image-2.1-Uncensored-Omni-Quantized\qwen-image-2.1-step90000-FP8-comfy.safetensors --vae C:\m\Qwen-Image-2.1\vae\qwen_image_2.1_vae_bf16.safetensors " +
            @"--llm C:\m\Qwen3-VL-8B-Instruct-GGUF\Qwen3VL-8B-Instruct-Q4_K_M.gguf --lora-model-dir C:\m\Qwen-Image-2.1-Uncensored-Omni-LoRA-v0.1 " +
            @"--taesd C:\m\taeqi2_1\taeqi2_1.safetensors --taesd-preview-only -p a cat <lora:chatrlabs-omni-turbo-8step-fp32:1> --cfg-scale 1 --steps 8 -W 1024 -H 1024 -s 42 -o o.png" && omniRun.Prompt == "a cat",
            "LoRA: sd-cli gets its folder and the prompt sent gets its tag (the settings' prompt unchanged)");
        omniRun.Prompt = "a cat <lora:chatrlabs-omni-turbo-8step-fp32:1>";
        Check(Args(omni, omniRun, Paths(omni, "", [], root), "o.png") is var tagged && tagged[tagged.IndexOf("-p") + 1] == omniRun.Prompt, "LoRA: a prompt with the tag already gets it once");
        // sd-server: the model files and Low VRAM start it; the rest is each generation's request
        var (omniContext, omniRequest) = ServerArgs(omni, new() { Prompt = "a cat", Negative = "x", Steps = 8, Cfg = 2.5, Seed = 42, Width = 768, Height = 512, Batch = 2, Sampler = "euler", LowVram = true },
            Paths(omni, "", [], root));
        Check(string.Join(" ", omniContext) ==
            @"--diffusion-model C:\m\Qwen-Image-2.1-Uncensored-Omni-Quantized\qwen-image-2.1-step90000-FP8-comfy.safetensors --vae C:\m\Qwen-Image-2.1\vae\qwen_image_2.1_vae_bf16.safetensors " +
            @"--llm C:\m\Qwen3-VL-8B-Instruct-GGUF\Qwen3VL-8B-Instruct-Q4_K_M.gguf --lora-model-dir C:\m\Qwen-Image-2.1-Uncensored-Omni-LoRA-v0.1 " +
            @"--taesd C:\m\taeqi2_1\taeqi2_1.safetensors --taesd-preview-only --offload-to-cpu --vae-tiling",
            "sd-server context: the model files, the LoRA folder, the preview's tiny autoencoder and Low VRAM");
        Check(omniRequest.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ==
            @"{""prompt"":""a cat"",""negative_prompt"":"""",""width"":768,""height"":512,""seed"":42,""batch_count"":2," +
            @"""sample_params"":{""sample_steps"":8,""guidance"":{""txt_cfg"":2.5},""sample_method"":""euler""},""preview"":""tae"",""preview_interval"":1,""lora"":[{""path"":""chatrlabs-omni-turbo-8step-fp32.safetensors"",""multiplier"":1}]}",
            "sd-server request: the LoRA by file name (not a prompt tag, which sd-server ignores), size, seed, batch, steps, cfg, sampler");
        Check(ServerArgs(omni, new() { Prompt = "a dog <lora:chatrlabs-omni-turbo-8step-fp32:0.5> <lora:missing:1>, park" }, Paths(omni, "", [], root)).Request is var tagged2 &&
            (string?)tagged2["prompt"] == "a dog, park" && tagged2["lora"]!.AsArray().Count == 1 && (double?)tagged2["lora"]![0]!["multiplier"] == 0.5,
            "sd-server: a typed tag's weight is kept, a tag for a LoRA that isn't there is dropped, and neither stays in the prompt");
        Check(ServerArgs(sdxl, new() { Prompt = "p", Negative = "n", Scheduler = "karras", InitImage = @"C:\in.png", Strength = 0.6 }, Paths(sdxl, "", [], root)).Request is var img &&
            (string?)img["negative_prompt"] == "n" && (string?)img["sample_params"]!["scheduler"] == "karras" && (double?)img["strength"] == 0.6, "sd-server request: negative, scheduler, strength");
        Check(ServerArgs(z, new() { Prompt = "another", Seed = 9, Width = 1024, Steps = 20, Cfg = 4, Batch = 3, Sampler = "euler" }, Paths(z, "", [], root)).Context.SequenceEqual(
            ServerArgs(z, new() { Prompt = "a cat", Seed = 1, Width = 512, Steps = 4, Cfg = 1 }, Paths(z, "", [], root)).Context), "the same model reuses the server whatever the prompt and numbers");
        Check(!ServerArgs(z, new() { Prompt = "p", LowVram = false }, Paths(z, "", [], root)).Context.SequenceEqual(ServerArgs(z, new() { Prompt = "p" }, Paths(z, "", [], root)).Context) &&
            !ServerArgs(z, new() { Prompt = "p" }, Paths(z, @"C:\x\z-image.gguf", [], root)).Context.SequenceEqual(ServerArgs(z, new() { Prompt = "p" }, Paths(z, "", [], root)).Context),
            "Low VRAM or another model file restarts it");
        // MOSS's Turbo LoRA switch: on, the LoRA folder and tag at 8 steps, CFG 1; off, neither at 20 steps, CFG 3 with its negative; a new server context
        var mossRecipe = Recipe("moss-image-sft");
        string[] Run(ImageRecipe r) => [.. Args(r, new() { Prompt = "p", Negative = "n", Steps = r.Steps, Cfg = r.Cfg, Sampler = r.Sampler, LowVram = false }, Paths(r, "", [], root), "o.png")];
        Check(Run(mossRecipe.Turbo(true)) is var on && on.Contains(LoraFlag) && on[Array.IndexOf(on, "-p") + 1] == "p <lora:HaDeS-MOSS-Turbo-8steps-v0.7:1>" &&
            on[Array.IndexOf(on, "--steps") + 1] == "8" && on[Array.IndexOf(on, "--cfg-scale") + 1] == "1" && !on.Contains("-n"),
            "MOSS Turbo LoRA on: the LoRA folder and tag, 8 steps, CFG 1, no negative");
        Check(Run(mossRecipe.Turbo(false)) is var off && !off.Contains(LoraFlag) && !off.Any(a => a.Contains("<lora:")) &&
            off[Array.IndexOf(off, "--steps") + 1] == "20" && off[Array.IndexOf(off, "--cfg-scale") + 1] == "3" && off[Array.IndexOf(off, "-n") + 1] == "n",
            "MOSS Turbo LoRA off: no LoRA, 20 steps, CFG 3, its negative");
        Check(!ServerArgs(mossRecipe.Turbo(false), new() { Prompt = "p" }, Paths(mossRecipe.Turbo(false), "", [], root)).Context.SequenceEqual(
            ServerArgs(mossRecipe, new() { Prompt = "p" }, Paths(mossRecipe, "", [], root)).Context), "the Turbo LoRA switch restarts sd-server");
        Check(TurboFlip(mossRecipe, false, 8, 1, "euler") == (20, 3.0, "") && TurboFlip(mossRecipe, true, 20, 3, "") == (8, 1.0, "euler") &&
            TurboFlip(mossRecipe, false, 12, 1, "euler") == (12, 3.0, "") && TurboFlip(mossRecipe, true, 12, 3, "") == (12, 1.0, "euler"),
            "the switch moves steps, guidance and sampler that are the defaults; hand-edited steps stay");
        Check(Recipes.Where(r => r.Plain is not null).Select(r => r.Id).SequenceEqual(["qwen-image-2.1-omni", "moss-image-sft"]) &&
            Recipes.All(r => r.Plain is null == !r.Files.Any(f => f.Flag == LoraFlag)), "the recipes with a LoRA have the switch, no others");
        // the LoRA strength: MOSS's v0.7 LoRA at the page's weight, in the invariant culture; kept in the picture's .json and the settings' per-recipe list
        Check(mossRecipe.Files.Single(f => f.Flag == LoraFlag) is { Path: "HaDeS-MOSS-Turbo-8steps-v0.7.safetensors", Size: 3564208 }, "MOSS's LoRA is HaDeS v0.7");
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE"); // "0,7" if the culture leaked in
        string Tag(double w) => Args(mossRecipe, new() { Prompt = "p", Steps = 8, Cfg = 1, LoraStrength = w }, Paths(mossRecipe, "", [], root), "o.png") is var a ? a[a.IndexOf("-p") + 1] : "";
        var (tag07, tag1) = (Tag(0.7), Tag(1));
        CultureInfo.CurrentCulture = culture;
        Check(tag07 == "p <lora:HaDeS-MOSS-Turbo-8steps-v0.7:0.7>" && tag1 == "p <lora:HaDeS-MOSS-Turbo-8steps-v0.7:1>", $"the LoRA tag carries the strength ({tag07} / {tag1})");
        Check(JsonSerializer.Deserialize<ImageSettings>(JsonSerializer.Serialize(new ImageSettings { LoraStrength = 0.7 }))!.LoraStrength == 0.7 && new ImageSettings().LoraStrength == 1 &&
            JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(new AppSettings { ImageLoraStrength = { ["moss-image-sft"] = 0.85 } }))!.ImageLoraStrength["moss-image-sft"] == 0.85,
            "the strength survives the picture's .json (1 by default) and the settings");
        // the single Extra LoRA of a settings file from 1e7a979 moves into slot 1, and is not written back; the slots survive the picture's .json
        Check(AppSettings.Parse("""{"ImageExtraLora":{"moss-image-sft":"a.gguf"},"ImageExtraLoraStrength":{"moss-image-sft":0.6},"ImageLoras":{"z-image":[{"File":"b.gguf","Strength":1.1}]}}""") is var migrated &&
            migrated.ImageLoras["moss-image-sft"].SequenceEqual([new LoraPick("a.gguf", 0.6)]) && migrated.ImageLoras["z-image"].SequenceEqual([new LoraPick("b.gguf", 1.1)]) &&
            !JsonSerializer.Serialize(migrated).Contains("ImageExtraLora") &&
            JsonSerializer.Deserialize<ImageSettings>(JsonSerializer.Serialize(new ImageSettings { Loras = [new("a.gguf", 0.6), new("b.gguf")] }))!.Loras.SequenceEqual([new LoraPick("a.gguf", 0.6), new LoraPick("b.gguf", 0.8)]),
            "the Extra LoRA's settings move into LoRA slot 1; the slots survive the settings and the picture's .json");
        // the LoRA slots: a .gguf beside MOSS's turbo LoRA, their tags after the turbo one in order, a trigger at the prompt's start once, with the switch off too
        var xroot = Directory.CreateTempSubdirectory("ao-xlora-").FullName;
        try
        {
            const string xname = "MOSS-Image-NSFW-Uncensored-LoRA-Alternative-1750-F16", x2 = "MOSS-Image-NSFW-Uncensored-LoRA-v2", detail = "detail-slider";
            var xdir = Path.Combine(xroot, "HaDeS-MOSS-Turbo");
            Directory.CreateDirectory(xdir);
            foreach (var f in new[] { xname + ".gguf", x2 + ".safetensors", detail + ".safetensors" })
                File.WriteAllBytes(Path.Combine(xdir, f), [0]);
            var mossOff = mossRecipe.Turbo(false);
            const string turboTag = "<lora:HaDeS-MOSS-Turbo-8steps-v0.7:1>";
            ImageSettings X(string prompt, params LoraPick[] picks) => new() { Prompt = prompt, Steps = 8, Cfg = 1, Loras = [.. picks] };
            ImageSettings X1(string prompt) => X(prompt, new LoraPick(xname + ".gguf"));
            string[] XArgs(ImageRecipe r, ImageSettings s) => [.. Args(r, s, Paths(r, "", [], xroot), "o.png", LoraFolder(r, "", [], xroot))];
            string XPrompt(string[] a) => a[Array.IndexOf(a, "-p") + 1];
            Check(XArgs(mossRecipe, X1("a cat")) is var xon && xon.Count(a => a == LoraFlag) == 1 && xon[Array.IndexOf(xon, LoraFlag) + 1] == xdir &&
                XPrompt(xon) == $"moss_xvstyle, a cat {turboTag} <lora:{xname}:0.8>", "a LoRA, Turbo on: both tags, one LoRA folder, the trigger first");
            Check(XArgs(mossOff, X1("a cat")) is var xoff && xoff.Count(a => a == LoraFlag) == 1 && xoff[Array.IndexOf(xoff, LoraFlag) + 1] == xdir &&
                XPrompt(xoff) == $"moss_xvstyle, a cat <lora:{xname}:0.8>", $"a LoRA, Turbo off: the LoRA folder still, only the picked tag ({string.Join(" ", xoff)})");
            Check(XPrompt(XArgs(mossRecipe, X1("Moss_XVStyle, a cat"))) == $"Moss_XVStyle, a cat {turboTag} <lora:{xname}:0.8>", "LoRAs: a typed trigger is not doubled");
            Check(XPrompt(XArgs(mossRecipe, X("a cat"))) == $"a cat {turboTag}" && XPrompt(XArgs(mossRecipe, X("a cat", new LoraPick("gone.gguf")))) == $"a cat {turboTag}" &&
                !XArgs(mossOff, X("a cat")).Contains(LoraFlag) && XPrompt(XArgs(mossOff, X("a cat"))) == "a cat",
                "no LoRA picked (or its file gone): the arguments as before");
            Check(XPrompt(XArgs(mossRecipe, X("a cat", new LoraPick(detail + ".safetensors", 0.5), new LoraPick(xname + ".gguf", 0.9)))) is var two &&
                two == $"moss_xvstyle, a cat {turboTag} <lora:{detail}:0.5> <lora:{xname}:0.9>", $"two LoRAs: two tags in the picks' order, each with its strength ({two})");
            Check(XPrompt(XArgs(mossRecipe, X("a cat", new LoraPick(xname + ".gguf", 0.8), new LoraPick(xname + ".gguf", 0.3)))) is var dup &&
                dup == $"moss_xvstyle, a cat {turboTag} <lora:{xname}:0.8>", $"LoRAs: a duplicate pick is skipped, the first kept ({dup})");
            Check(XPrompt(XArgs(mossOff, X("a cat", new LoraPick("gone.gguf", 1), new LoraPick(detail + ".safetensors", 0.5)))) is var gone &&
                gone == $"a cat <lora:{detail}:0.5>", $"LoRAs: a missing file is skipped, the next pick kept ({gone})");
            Check(XPrompt(XArgs(mossOff, X("a cat", new LoraPick(xname + ".gguf", 0.8), new LoraPick(x2 + ".safetensors", 0.7)))) is var trig &&
                trig == $"moss_xvstyle, a cat <lora:{xname}:0.8> <lora:{x2}:0.7>", $"LoRAs: two picks with one trigger add it once ({trig})");
            Check(ServerArgs(mossRecipe, X("a cat", new LoraPick(xname + ".gguf", 0.6), new LoraPick(detail + ".safetensors", 1.2)), Paths(mossRecipe, "", [], xroot)).Request is var xreq &&
                (string?)xreq["prompt"] == "moss_xvstyle, a cat" && xreq["lora"] is JsonArray { Count: 3 } xl &&
                (string?)xl[0]!["path"] == "HaDeS-MOSS-Turbo-8steps-v0.7.safetensors" && (double?)xl[0]!["multiplier"] == 1 &&
                (string?)xl[1]!["path"] == xname + ".gguf" && (double?)xl[1]!["multiplier"] == 0.6 &&
                (string?)xl[2]!["path"] == detail + ".safetensors" && (double?)xl[2]!["multiplier"] == 1.2,
                $"sd-server: every picked LoRA in \"lora\" by its file name in the LoRA folder, with its multiplier ({xreq.ToJsonString()})");
        }
        finally { Directory.Delete(xroot, true); }
        JsonNode Job(string json) => JsonNode.Parse(json)!;
        Check(JobProgress(Job("""{"status":"generating","progress":{"stage":"sampling","completed":3,"total":8,"stage_elapsed_ms":3690}}"""), true) == new ImageProgress(3, 8, "1.23 s/it", false) &&
            JobProgress(Job("""{"status":"generating","progress":{"stage":"sampling","completed":4,"total":8,"stage_elapsed_ms":1000}}"""), false) is { Speed: "4.00 it/s" } &&
            JobProgress(Job("""{"status":"generating","progress":{"stage":"sampling","completed":0,"total":8,"stage_elapsed_ms":9000}}"""), true) is { Loading: true } &&
            JobProgress(Job("""{"status":"generating","progress":{"stage":"sampling","completed":0,"total":8}}"""), false) is { Loading: false, Steps: 8 } &&
            JobProgress(Job("""{"status":"generating","progress":{"stage":"vae_decode","completed":null,"total":null}}"""), false) is null,
            "sd-server job progress: steps and speed, loading only on a fresh server");
        // step previews: the tiny autoencoder's when the recipe has one, else the latent projection; a job's frame with its pass and step
        Check((string?)ServerArgs(z with { Files = z.Files[..3] }, new() { Prompt = "p" }, Paths(z with { Files = z.Files[..3] }, "", [], root)).Request["preview"] == "proj" &&
            Recipes.All(r => r.Files.Count(f => f.Flag == TaesdFlag) == 1), "every recipe previews with its tiny autoencoder; without one, the projection");
        Check(JobPreview(Job("""{"status":"generating","preview":{"pass":1,"step":3,"total_steps":8,"b64_json":"iVBORw=="}}""")) is (1, 3, [0x89, 0x50, 0x4E, 0x47]) &&
            JobPreview(Job("""{"status":"generating","preview":null}""")) is null && JobPreview(Job("""{"status":"queued"}""")) is null &&
            JobPreview(Job("""{"preview":{"pass":1,"step":1,"b64_json":"not base64!"}}""")) is null, "sd-server job preview: the frame, none, or unreadable");
        // the models folder: image models only (no chat GGUF, no parts), one per name and size; their parts found there or downloaded
        var folder = Path.Combine(Path.GetTempPath(), $"AgentOrchestrator-imgscan-{Guid.NewGuid():N}");
        try
        {
            foreach (var (rel, bytes) in new[] { (@"a\MOSS-Image-SFT-Q8_0.gguf", 3), (@"a\diffusion_models\MOSS\MOSS-Image-SFT-Q8_0.gguf", 3), (@"b\Qwen3.5-9B-Q8_0.gguf", 2),
                (@"b\Qwen3.5-9B-mmproj-F16.gguf", 1), (@"c\gemma-4-E4B-it-Q4_K_M.gguf", 1), (@"d\Qwen-Image-2.1-text_encoder-INT8.safetensors", 1), (@"d\qwen-image-2.1-Q4_K_M.gguf", 1),
                (@"e\Z-Image-Turbo-FP8.safetensors", 1), (@"e\notes.txt", 1), (@"f\flux-2-klein-4b-Q5_K_M.gguf", 1), (@"f\flux-2-klein-9b-Q4_0.gguf", 1),
                (@"g\Qwen3-4B-Instruct-2507-Q4_K_M.gguf", 1), (@"h\diffusion_models\qwen-image-2.1-omni-step90000-FP8-comfy.safetensors", 1),
                (@"h\text_encoders\qwen3vl_8b_int8_convrot.safetensors", 1), (@"h\vae\qwen_image_2.1_vae_bf16.safetensors", 1), (@"h\loras\chatrlabs-omni-turbo-8step-fp32.safetensors", 1),
                (@"t\qwen-image-2.1-turbo-Q8_0.gguf", 1), (@"t\Qwen3VL-8B-Instruct-Q8_0.gguf", 1), (@"t\qwen_image_2.1_vae_bf16.safetensors", 1), (@"t\taeqi2_1.safetensors", 1) })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, rel))!);
                File.WriteAllBytes(Path.Combine(folder, rel), new byte[bytes]);
            }
            var (found, all) = ScanFolder(folder);
            Check(string.Join(",", found.Select(m => $"{m.Recipe.Id}={Path.GetFileName(m.Path)}")) ==
                "z-image-turbo=Z-Image-Turbo-FP8.safetensors,flux2-klein-4b=flux-2-klein-4b-Q5_K_M.gguf,qwen-image-2.1-omni=qwen-image-2.1-omni-step90000-FP8-comfy.safetensors,qwen-image-2.1=qwen-image-2.1-Q4_K_M.gguf,qwen-image-2.1-turbo=qwen-image-2.1-turbo-Q8_0.gguf,moss-image-sft=MOSS-Image-SFT-Q8_0.gguf", "the folder's image models");
            Check(ScanFolder(folder, Path.Combine(folder, "t"), "", Path.Combine(folder, "gone")).Files.Count == all.Count &&
                ScanFolder(Path.Combine(folder, "e"), Path.Combine(folder, "t")).Models.Select(m => m.Recipe.Id).SequenceEqual(["z-image-turbo", "qwen-image-2.1-turbo"]),
                "two folders (the image models folder and the hub's Save to): both scanned, one inside the other listed once");
            var klein = found.First(m => m.Recipe.Id == "flux2-klein-4b");
            var kleinPaths = Paths(klein.Recipe, klein.Path, all, root);
            Check(kleinPaths[0] == klein.Path && kleinPaths[1] == LocalPath(root, klein.Recipe.Files[1]) && kleinPaths[2] == LocalPath(root, klein.Recipe.Files[2]),
                "Klein: its own model, VAE and Qwen3-4B downloaded (the Instruct-2507 file is not its text encoder)");
            var omniLocal = found.First(m => m.Recipe.Id == "qwen-image-2.1-omni");
            var omniPaths = Paths(omniLocal.Recipe, omniLocal.Path, all, root);
            Check(omniPaths.SequenceEqual([omniLocal.Path, Path.Combine(folder, @"h\vae\qwen_image_2.1_vae_bf16.safetensors"), Path.Combine(folder, @"h\text_encoders\qwen3vl_8b_int8_convrot.safetensors"),
                Path.Combine(folder, @"h\loras\chatrlabs-omni-turbo-8step-fp32.safetensors"), LocalPath(root, omniLocal.Recipe.Files[4])]), "Omni: its own model, the folder's VAE, Qwen3-VL-8B and LoRA, the preview's TAE downloaded");
            Check(Args(omniLocal.Recipe, new() { Prompt = "p" }, omniPaths, "o.png") is var omniArgs && omniArgs[omniArgs.IndexOf("--lora-model-dir") + 1] == Path.Combine(folder, @"h\loras") &&
                omniArgs[omniArgs.IndexOf("-p") + 1] == "p <lora:chatrlabs-omni-turbo-8step-fp32:1>", "Omni: the folder's LoRA goes as its folder and the prompt's tag");
            // a hub download's own folder: its encoder, VAE and preview beside it are preferred to others in the models folder; a pick among two encoders holds
            var turbo = found.First(m => m.Recipe.Id == "qwen-image-2.1-turbo");
            var turboPaths = Paths(turbo.Recipe, turbo.Path, all, root);
            var otherEncoder = Path.Combine(folder, @"h\text_encoders\qwen3vl_8b_int8_convrot.safetensors");
            Check(turboPaths.Skip(1).SequenceEqual(new[] { "qwen_image_2.1_vae_bf16.safetensors", "Qwen3VL-8B-Instruct-Q8_0.gguf", "taeqi2_1.safetensors" }.Select(n => Path.Combine(folder, "t", n))), "a model's own folder: its parts beside it first");
            Check(Choices(turbo.Recipe.Files[2], turbo.Path, all).Count == 1 && Choices(omniLocal.Recipe.Files[2], turbo.Path, all) is [var ownEnc, var other] && ownEnc == turboPaths[2] && other == otherEncoder, "two encoders to choose from, its own first");
            Check(Paths(omniLocal.Recipe, turbo.Path, all, root, new Dictionary<string, string> { ["--llm"] = otherEncoder })[2] == otherEncoder &&
                Paths(omniLocal.Recipe, turbo.Path, all, root, new Dictionary<string, string> { ["--llm"] = @"C:\gone.gguf" })[2] == turboPaths[2] &&
                ModelFolderPath(@"C:\s", "unsloth/Qwen-Image-2.1-Turbo-GGUF", turbo.Recipe.Files[1]) == @"C:\s\Qwen-Image-2.1-Turbo-GGUF\qwen_image_2.1_vae_bf16.safetensors",
                "a model's own folder: its parts beside it first; a picked part holds while it is there");
            var moss = found[^1];
            var paths = Paths(moss.Recipe, moss.Path, all, root);
            Check(paths[0] == moss.Path && paths[2] == Path.Combine(folder, @"b\Qwen3.5-9B-Q8_0.gguf") && paths[1] == LocalPath(root, moss.Recipe.Files[1]) &&
                paths[3] == LocalPath(root, moss.Recipe.Files[3]), "MOSS: its own model, the folder's Qwen3.5-9B, the rest downloaded");
            // a MOSS downloaded before its LoRA: only the LoRA is missing (the switch off: nothing)
            var installed = Path.Combine(folder, "dl");
            foreach (var f in moss.Recipe.Files.Where(f => f.Flag != LoraFlag))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LocalPath(installed, f))!);
                File.WriteAllBytes(LocalPath(installed, f), [1]);
            }
            Check(Missing(moss.Recipe, "", [], installed) is [{ Flag: LoraFlag, Repo: "DeVilDoNia/HaDeS-MOSS-Turbo" }] && Missing(moss.Recipe.Turbo(false), "", [], installed) is [],
                "an installed MOSS lists only its LoRA as missing");
            // the hub's download plan for Omni into <save>\<repo name>\: an encoder chosen (or here) is required; parts here are skipped
            var (save, imgRoot) = (Path.Combine(folder, "save"), Path.Combine(folder, "img"));
            var omniDir = Path.Combine(save, "Qwen-Image-2.1-Uncensored-Omni-Quantized");
            var encoders = Quants(omni.Files[2], """[{"type":"file","path":"Qwen3VL-8B-Instruct-Q4_K_M.gguf","size":5},{"type":"file","path":"Qwen3VL-8B-Instruct-Q8_0.gguf","size":9}]""");
            var (q4, q8) = (encoders[0], encoders[1]);
            static string Plan(List<(string Repo, HubDownloadFile File, string Target)>? plan) => plan is null ? "null" : string.Join(",", plan.Select(p => Path.GetFileName(p.Target)));
            Check(q8 is { Repo: "Qwen/Qwen3-VL-8B-Instruct-GGUF", Flag: "--llm", Path: "Qwen3VL-8B-Instruct-Q8_0.gguf", Size: 9 }, "an encoder's quants");
            Check(Plan(HubPlan(omni, omni.Files[0], null, omni.Files[3], save, [], imgRoot)) == "null" && Plan(HubPlan(omni, omni.Files[0], null, null, save, all, imgRoot)) != "null",
                "no text encoder chosen: no plan, unless one is here");
            Check(HubPlan(omni, omni.Files[0], q4, null, save, [], imgRoot) is [var m, var e, var v, var t] && m.Target == Path.Combine(omniDir, "qwen-image-2.1-step90000-FP8-comfy.safetensors") &&
                (m.Repo, e.Repo, e.File.Name, v.File.Name, t.Repo) == (omni.Files[0].Repo, q4.Repo, q4.Path, "vae/qwen_image_2.1_vae_bf16.safetensors", "madebyollin/taeqi2_1") &&
                new[] { e, v, t }.All(p => Path.GetDirectoryName(p.Target) == omniDir), "a whole Omni: model, encoder, VAE and preview into its folder");
            Check(Plan(HubPlan(omni, omni.Files[0], q8, null, save, [.. all, @"x\qwen-image-2.1-step90000-FP8-comfy.safetensors"], imgRoot)) == "qwen-image-2.1-step90000-FP8-comfy.safetensors,taeqi2_1.safetensors",
                "the Q8_0 encoder and the VAE here are skipped; a model elsewhere is not its own");
            Check(Plan(HubPlan(omni, omni.Files[0], q4, null, save, all, imgRoot)).Contains("Qwen3VL-8B-Instruct-Q4_K_M.gguf"), "another encoder quant here is not the one chosen");
            foreach (var f in new[] { omni.Files[0], q4, omni.Files[1] })
            {
                Directory.CreateDirectory(omniDir);
                File.WriteAllBytes(Target(f), [1]);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(LocalPath(imgRoot, omni.Files[4]))!);
            File.WriteAllBytes(LocalPath(imgRoot, omni.Files[4]), [1]);
            string Target(ImageFile f) => ModelFolderPath(save, omni.Files[0].Repo, f);
            Check(Plan(HubPlan(omni, omni.Files[0], q4, omni.Files[3], save, [], imgRoot)) == "chatrlabs-omni-turbo-8step-fp32.safetensors" &&
                Plan(HubPlan(omni, omni.Files[0], q8, null, save, [], imgRoot)) == "Qwen3VL-8B-Instruct-Q8_0.gguf", "an installed Omni plans only the LoRA or the other encoder");
            // the model list's rows: MOSS-Image-SFT in any quant or format is the recipe's (its quant list), Base its own row; a family
            // without its recipe in the list is a row named by the file, quant stripped
            var zFile = new LocalModel(Recipe("z-image-turbo"), @"C:\m\Z-Image-Turbo-FP8.safetensors");
            var grouped = GroupLocal([mossRecipe], new[] { @"C:\i\MOSS-Image-SFT-GGUF\MOSS-Image-SFT-Q4_K.gguf", @"C:\i\MOSS-Image-SFT-GGUF\MOSS-Image-SFT-Q8_0.gguf",
                @"D:\m\moss_image_sft_bf16.safetensors", @"D:\m\MOSS-Image-Base-BF16.gguf" }.Select(p => new LocalModel(mossRecipe, p)).Append(zFile));
            Check(grouped is [{ Own: true, Name: "MOSS-Image SFT", Files.Count: 3 } sft, { Own: false, Name: "MOSS-Image Base", Files: [var mossBase] }, { Own: false, Name: "Z-Image-Turbo", Files: [var zRow] }] &&
                sft.Recipe == mossRecipe && mossBase.Path.EndsWith("Base-BF16.gguf") && zRow == zFile &&
                sft.Files.Select(f => QuantLabel(f.Path)).SequenceEqual(["Q4_K", "Q8_0", "BF16"]) && QuantLabel("model-fp8.scaled.safetensors") == "FP8",
                $"GroupLocal: the model rows and their quants ({string.Join("; ", grouped.Select(g => $"{g.Name} {g.Own} {g.Files.Count}"))})");
            Check(QuantLabel("flux1-krea-dev-FP8-comfy.safetensors") == "FP8" && QuantLabel("flux1-dev-fp8_e4m3fn.safetensors") == "FP8_E4M3FN",
                $"QuantLabel: only the precision token ({QuantLabel("flux1-krea-dev-FP8-comfy.safetensors")})");
            // the page's rows: the recipes (Z-Image with its FP8, MOSS SFT with its three files), then MOSS Base; a saved pick finds
            // its row and quant entry; a file named as a repo quant is that entry, not a second one
            var zRecipe = Recipe("z-image-turbo");
            var bf16 = @"D:\m\moss_image_sft_bf16.safetensors";
            var rows = ModelRows([zRecipe, mossRecipe], new[] { @"C:\i\MOSS-Image-SFT-GGUF\MOSS-Image-SFT-Q4_K.gguf", @"C:\i\MOSS-Image-SFT-GGUF\MOSS-Image-SFT-Q8_0.gguf",
                bf16, @"D:\m\MOSS-Image-Base-BF16.gguf" }.Select(p => new LocalModel(mossRecipe, p)).Append(zFile).Append(new LocalModel(zRecipe, @"C:\m\z_image_turbo-Q4_K.gguf")));
            List<ImageFile> zRepo = [zRecipe.Files[0], zRecipe.Files[0] with { Path = "z_image_turbo-Q8_0.gguf" }];
            var zq = rows.Count > 0 ? QuantEntries(rows[0], zRepo) : [];
            Check(rows is [{ Key: "z-image-turbo", IsRecipe: true, Files.Count: 2 }, { Key: "moss-image-sft", IsRecipe: true, Files.Count: 3 }, { Key: "MOSS-Image Base", IsRecipe: false, Files.Count: 1 }] &&
                PickAt(rows, "moss-image-sft", bf16.ToUpperInvariant()) == (1, bf16) && PickAt(rows, "moss-image-sft", @"D:\m\MOSS-Image-Base-BF16.gguf") == (2, @"D:\m\MOSS-Image-Base-BF16.gguf") &&
                PickAt(rows, "z-image-turbo", "") == (0, "") && PickAt(rows, "z-image-turbo", @"C:\gone.gguf") == (0, "") && PickAt(rows, "nope", "") == (-1, "") &&
                zq.Select(e => e.Repo?.Path ?? QuantLabel(e.Local)).SequenceEqual(["z_image_turbo-Q4_K.gguf", "z_image_turbo-Q8_0.gguf", "FP8"]) && zq.FindIndex(e => e.Local == zFile.Path) == 2 &&
                QuantEntries(rows[1], [mossRecipe.Files[0]]).FindIndex(e => e.Local == bf16) > 0 && QuantEntries(rows[2], zRepo) is [(null, var baseFile)] && baseFile.EndsWith("Base-BF16.gguf"),
                $"ModelRows/PickAt/QuantEntries: the page's rows, picks and quant entries ({string.Join("; ", rows.Select(r => $"{r.Key} {r.IsRecipe} {r.Files.Count}"))} | {string.Join(",", zq.Select(e => e.Repo?.Path ?? e.Local))})");
            // the Images page's scan: the image models folder's recipe download is the recipe, another quant there a model
            Directory.CreateDirectory(Path.GetDirectoryName(LocalPath(imgRoot, Recipes[0].Files[0]))!);
            File.WriteAllBytes(LocalPath(imgRoot, Recipes[0].Files[0]), [1]);
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(LocalPath(imgRoot, Recipes[0].Files[0]))!, "z_image_turbo-Q8_0.gguf"), [2]);
            Check(ScanImages(imgRoot) is var (imgModels, imgFiles) && imgModels.Select(i => Path.GetFileName(i.Path)).SequenceEqual(["z_image_turbo-Q8_0.gguf"]) &&
                imgFiles.Contains(LocalPath(imgRoot, Recipes[0].Files[0])), "the image models folder: a recipe's download is not listed twice");
            // quants: the repo's model files smallest first, not its parts or folders; picking one swaps only the main file
            var zi = Defaults[0];
            var quants = Quants(zi, """[{"type":"file","path":"z_image_turbo-Q8_0.gguf","size":7},{"type":"file","path":"z_image_turbo-Q4_K.gguf","size":4},""" +
                """{"type":"file","path":"README.md","size":1},{"type":"file","path":"z_image_turbo-mmproj-F16.gguf","size":2},{"type":"directory","path":"old.gguf","size":0},""" +
                """{"type":"file","path":"z_image_turbo-BF16.safetensors","size":12}]""");
            Check(string.Join(",", quants.Select(q => $"{QuantName(q.Path)}={q.Size}")) == "Q4_K=4,Q8_0=7,BF16=12" && quants.All(q => q.Repo == zi.Files[0].Repo && q.Flag == zi.Files[0].Flag),
                "the quants in a repo listing");
            Check(QuantName("flux-3-image-klein-pup-UD-Q4_K_XL.gguf") == "UD-Q4_K_XL" && QuantName("qwen-image-2.1-step90000-FP8-comfy.safetensors") == "FP8-COMFY" &&
                QuantName("sd_xl_base_1.0.safetensors") == "sd_xl_base_1.0", "quant names");
            SetQuant(zi.Id, quants[1]);
            Check(Recipes[0].Files[0].Path == "z_image_turbo-Q8_0.gguf" && Recipes[0].Files[1..].SequenceEqual(zi.Files[1..]) && Recipes[0].TotalSize == zi.TotalSize - zi.Files[0].Size + 7,
                "a picked quant is the recipe's main file, its parts the same");
            SetQuant(zi.Id, null);
            Check(ReferenceEquals(Recipes[0], zi), "no quant: the shipped recipe");
        }
        finally { Directory.Delete(folder, recursive: true); }
        Check(Size("16:9", 1024, 32) == (1024, 576) && Size("16:9", 1024, 64) == (1024, 576), "16:9 at 1024");
        Check(Size("16:9", 1536, 32) == (1536, 864) && Size("16:9", 1536, 64) == (1536, 896), "16:9 at 1536 rounds to the multiple");
        Check(Size("9:16", 1024, 64) == (576, 1024) && Size("3:4", 768, 16) == (576, 768) && Size("1:1", 512, 64) == (512, 512), "portrait and square sizes");
        Check(Size("4:5", 1024, 16) == (816, 1024) && Size("5:4", 1024, 16) == (1024, 816), "4:5 and 5:4 at 1024");
        Check(Pick(0, 832, 16) == 832 && Pick(1000, 832, 16) == 1008 && Pick(50, 832, 16) == 64 && Pick(99999, 832, 16) == 4096,
            "typed sizes: empty is the recommended one, others round to the multiple within 64-4096");
        Check(Linked(1024, "16:9", true, 16) == 576 && Linked(576, "16:9", false, 16) == 1024 && Linked(4096, "21:9", false, 16) == 4096, "a ratio links width and height");
        Check(Matches(1024, 448, "21:9", 16) && Matches(576, 1024, "9:16", 64) && !Matches(4096, 4096, "21:9", 16) && !Matches(1024, 1024, "4:3", 16), "a size matches its ratio within the rounding");
        Check(PresetLabel(Presets[3], true) == "Photo (2:3)" && PresetLabel(Presets[2], true) == "4:5" && PresetLabel(Presets[1], true) == "Square (1:1)" && PresetLabel(Presets[0], true) == "Custom",
            "the swap flips the presets' ratios");
        Check(RemoteAspect(1024, 576) == "16:9" && RemoteAspect(1000, 1000) == "1:1" && RemoteAspect(448, 1024) == "9:16" && RemoteAspect(1024, 448) == "21:9", "OpenRouter gets the nearest aspect ratio");
        Check(TailSince(["[E] an earlier job's error", "[I] job 2", "[E] out of memory"], 12, 10) == "[I] job 2\n[E] out of memory", "a generation reads only its own log lines");
        Check(TailSince(["a", "b"], 50, 10) == "a\nb" && TailSince(["a", "b"], 50, 50) == "", "older lines dropped: all kept; nothing new: none");
        var release = """
            {"tag_name": "master-1106-532d2c1", "assets": [
             {"name": "cudart-sd-bin-win-cu12-x64.zip", "browser_download_url": "u/cudart"},
             {"name": "sd-master-532d2c1-bin-Linux-Ubuntu-26.04-x86_64-vulkan.zip", "browser_download_url": "u/linux"},
             {"name": "sd-master-532d2c1-bin-win-cpu-x64.zip", "browser_download_url": "u/cpu"},
             {"name": "sd-master-532d2c1-bin-win-cuda12-x64.zip", "browser_download_url": "u/cuda"},
             {"name": "sd-master-532d2c1-bin-win-rocm-10.1.0-x64.zip", "browser_download_url": "u/rocm"},
             {"name": "sd-master-532d2c1-bin-win-vulkan-x64.zip", "browser_download_url": "u/vulkan"}]}
            """;
        Check(PickAssets(release, nvidia: true) is { Tag: "master-1106-532d2c1", Flavour: "CUDA 12", Urls: ["u/cuda", "u/cudart"] }, "NVIDIA: cuda12 + cudart");
        Check(PickAssets(release, nvidia: false) is { Flavour: "Vulkan", Urls: ["u/vulkan"] }, "no NVIDIA: vulkan");
        Check(PickAssets(release.Replace("cudart-sd", "x-sd").Replace("bin-win-vulkan", "bin-x"), nvidia: true) is { Flavour: "CPU", Urls: ["u/cpu"] }, "no cudart, no vulkan: cpu");
        var at = new DateTime(2026, 11, 18, 9, 5, 7);
        var one = OutputNames(@"C:\i", at, 7, 1);
        Check(one.Output == @"C:\i\20261118-090507-7.png" && one.Files is [(@"C:\i\20261118-090507-7.png", @"C:\i\20261118-090507-7.png", 7)], "one picture");
        var three = OutputNames(@"C:\i", at, 7, 3);
        Check(three.Output == @"C:\i\20261118-090507-7.png" && three.Files.Select(f => (f.Written, f.Final, f.Seed)).SequenceEqual(new[]
        {
            (@"C:\i\20261118-090507-7_0.png", @"C:\i\20261118-090507-7.png", 7L), (@"C:\i\20261118-090507-7_1.png", @"C:\i\20261118-090507-8.png", 8L),
            (@"C:\i\20261118-090507-7_2.png", @"C:\i\20261118-090507-9.png", 9L),
        }), "a batch: sd-cli's _0, _1, _2 renamed by seed");
    }
}
