using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NeedleTest;                 // FgCallParser, ToolCallValidator, SmartHomeTools, AgentInfoApis
using SentisSkills.Inference;     // FunctionGemmaGenerator
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using VoiceAgent;                 // AppLanguage, NativeCommands, SpeechOutput, ModelRoots
using VoiceAgent.Info;            // InfoAgent, AnswerWriter, LlmClient: the same web answers and language model as VoiceAgentDemo

/// <summary>
/// Model → scene connector. Turns a natural-language command into on-device tool
/// calls (FunctionGemmaGenerator), validates them against the schema gate, and
/// drives <see cref="HomeDeviceController"/> (Tiger walks to the room, then the
/// device acts). Info tools hit live APIs; web_search runs the same search and answer
/// writer as the VoiceAgentDemo scene (<see cref="InfoAgent"/> + qwen via Ollama), and
/// anything the model can't handle goes to that language model instead of dead-ending
/// on a refusal. Every reply shows in Tiger's bubble and is spoken (Supertonic 3).
///
/// This is the ONLY layer that knows about the model. Swapping the .onnx and dev
/// block on the generator leaves this connector unchanged.
///
/// Language: replies follow the selected <see cref="AppLanguage"/> (EN / KR / AR, <see cref="AgentReplies"/>). The
/// model was trained on English and Korean only, so an Arabic or Turkish command is first rewritten to the English command
/// it means (<see cref="ArabicCommands"/>, <see cref="TurkishCommands"/>); tool names, arguments and device IDs stay English.
/// </summary>
public class HomeAgentConnector : MonoBehaviour
{
    [Header("Modules")]
    [SerializeField] private FunctionGemmaGenerator _agent;
    [SerializeField] private HomeDeviceController _home;

    [Header("UI")]
    [SerializeField] private TMP_InputField _input;
    [SerializeField] private Button _sendButton;
    [SerializeField] private TMP_Text _status;             // bottom-left status
    // response shows in the speech bubble above Tiger's head.
    [SerializeField] private TigerSpeechBubble _bubble;

    [Header("Options")]
    [SerializeField] private bool _useCloudFallback = true;

    [Header("Language model (OpenAI-compatible chat completions): web answers and chat")]
    [SerializeField] private string _cloudEndpoint = LlmClient.DefaultEndpoint;
    [SerializeField] private string _cloudModel = LlmClient.DefaultModel;
    [Tooltip("reasoning_effort sent with each request: \"low\" for gpt-oss, \"none\" for hybrid thinking models " +
             "(qwen3.5) so they answer instead of thinking, empty for models without thinking (qwen2.5).")]
    [SerializeField] private string _cloudReasoningEffort = LlmClient.DefaultReasoningEffort;

    [Header("Voice reply (Supertonic 3)")]
    [SerializeField] private bool _speakReplies = true;
    [Tooltip("Speaks the replies; added at runtime when empty.")]
    [SerializeField] private SpeechOutput _speech;
    [Tooltip("Tiger's Supertonic voice (F1–F5, M1–M5).")]
    [SerializeField] private string _voice = "M1";

    // Persona pinned: gpt-oss otherwise introduces itself as "ChatGPT by OpenAI"
    // when asked who it is, which breaks the demo fiction.
    // The reply language is the selected one (AgentReplies.ReplyLanguageRule), not the user's.
    static string CloudSystemPrompt =>
        "You are Tiger, the friendly smart-home assistant tiger of this house. " +
        "Answer concisely and accurately. " + AgentReplies.ReplyLanguageRule + " " + AnswerWriter.SpokenStyle + " Never mention OpenAI, " +
        "ChatGPT, or what model you run on — you are simply Tiger. You CANNOT operate " +
        "devices yourself: if asked to control something (windows, aircon, volume, doors...), " +
        "say you can't do that here — NEVER claim you did it. One or two sentences.";
    // Logs go to Application.persistentDataPath (per-user app data dir, outside the repo),
    // so no machine-specific paths end up in source.
    static string SessionLogPath => Path.Combine(Application.persistentDataPath, "miniagent_session.log");
    // structured, machine-readable log of every turn (user + parsed calls) so real test
    // interactions can later be harvested back into training data (see harvest_logs.py).
    static string HarvestLogPath => Path.Combine(Application.persistentDataPath, "miniagent_harvest.jsonl");

    ToolCallValidator m_Validator;
    bool m_Busy, m_Ready;
    // Per-turn status timing segments: each network op (an info fetch, web_search's
    // retrieval, and its cloud-LLM synthesis) appends its own labelled entry, so the
    // status reads e.g. "web_search{q} 1600ms + fetch 240ms + cloud_llm 900ms".
    readonly List<string> m_NetSegs = new List<string>();
    // The user's own words when the turn is a single web search: the search and the answer read the question as asked
    // (FunctionGemma's query argument drops words, and garbles Arabic).
    string m_SearchText;
    LlmClient m_Llm;
    InfoAgent m_Info;

    public bool IsReady => m_Ready;
    public bool IsBusy => m_Busy;

    public void Submit(string text) { if (_input != null) { _input.text = text; ClampCaret(); } OnSend(); }

    /// <summary>
    /// Voice entry point: a final speech-to-text transcript runs the exact same turn as typed text. SenseVoice
    /// returns sentence case with trailing punctuation ("Turn off the kitchen lights."); that is trimmed so the
    /// model sees what a user would type.
    /// </summary>
    public void SubmitTranscript(string transcript)
    {
        var text = CleanTranscript(transcript);
        if (text.Length == 0) return;
        SessionLog($"VOICE {transcript}");
        Submit(text);
    }

    public static string CleanTranscript(string s) => (s ?? "").Trim().TrimEnd('.', '!', '?', '。', '！', '？', ' ').Trim();

    // After we assign _input.text programmatically (or keep it after sending), keep the
    // caret and selection at the end of the new text so the next keystroke appends.
    void ClampCaret()
    {
        if (_input == null) return;
        int end = _input.text != null ? _input.text.Length : 0;
        _input.caretPosition = end;
        _input.selectionAnchorPosition = end;
        _input.selectionFocusPosition = end;
    }

    void Start()
    {
        m_Validator = SmartHomeTools.Validator;
        if (_home == null) _home = FindAnyObjectByType<HomeDeviceController>();
        if (_agent == null) _agent = FindAnyObjectByType<FunctionGemmaGenerator>();
        // response shows in the speech bubble above Tiger's head
        if (_bubble == null) _bubble = FindAnyObjectByType<TigerSpeechBubble>(FindObjectsInactive.Include);
        if (_bubble != null) _bubble.gameObject.SetActive(true);
        if (_sendButton != null) _sendButton.onClick.AddListener(OnSend);
        if (_input != null) _input.onSubmit.AddListener(_ => OnSend());
        m_Llm = new LlmClient(_cloudEndpoint, _cloudModel, _cloudReasoningEffort);
        m_Info = new InfoAgent(new UnityWebClient()) { Writer = _useCloudFallback ? new AnswerWriter(m_Llm) : null };
        _ = m_Info.WarmupAsync();
        if (_useCloudFallback) _ = m_Llm.WarmupAsync();
        // Unity objects: an explicit null check, since a missing component isn't C# null for ??.
        if (_speakReplies && _speech == null) _speech = GetComponent<SpeechOutput>();
        if (_speakReplies && _speech == null) _speech = gameObject.AddComponent<SpeechOutput>();
        SetStatus("Loading model...");
        StyleUI();
        AppLanguage.Changed += OnLanguageChanged;
        SessionLog($"===== session start {System.DateTime.Now:yyyy-MM-dd HH:mm:ss} =====");
        StartCoroutine(Warmup());
    }

    IEnumerator Warmup()
    {
        yield return null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        yield return _agent.WarmupRoutine();   // on Android, copies the model out of the APK first
        yield return LoadVoice();
        sw.Stop();
        m_Ready = true;
        SetStatus($"Warmup {sw.ElapsedMilliseconds}ms");
        ShowResponse(AgentReplies.Greeting, 4f);
    }

    // Supertonic loads after FunctionGemma and before the mic's models (VoiceCommandInput waits for IsReady), so the
    // three loads don't stack into one long hitch. Without it the replies still show in the bubble.
    IEnumerator LoadVoice()
    {
        if (!_speakReplies || _speech == null) yield break;
        var prepare = ModelRoots.PrepareAsync().GetAwaiter();   // Android: copies the models out of the APK
        while (!prepare.IsCompleted) yield return null;
        try
        {
            prepare.GetResult();
            _speech.Voice = _voice;
            _speech.Load(ModelRoots.Tts);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[Voice] Supertonic didn't load, replies are text only: {e.Message}");
        }
    }

    /// <summary>Stops the spoken reply (the mic calls this before it listens, so the agent doesn't hear itself).</summary>
    public void StopSpeaking() { if (_speech != null) _speech.Stop(); }

    void OnSend()
    {
        var text = _input != null ? _input.text?.Trim() : null;
        if (string.IsNullOrEmpty(text) || m_Busy) return;
        // keep the typed text in the field after sending (do NOT clear it), but
        // RELEASE focus so gameplay keys (WASD / Space-to-jump) work again — a focused
        // InputField would otherwise swallow Space as a typed character.
        if (_input != null)
        {
            ClampCaret();
            _input.DeactivateInputField();
        }
        if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);
        SessionLog($"USER  {text}");
        StartCoroutine(Handle(text));
    }

    IEnumerator Handle(string user)
    {
        m_Busy = true;
        // Drive the turn's nested enumerators from a flat stack so every MoveNext runs inside
        // our try. An exception anywhere in the turn must not leave m_Busy stuck true, and Unity's
        // own nesting would abort the chain without resuming here. Real yields pass through to Unity.
        var stack = new Stack<IEnumerator>();
        stack.Push(HandleTurn(user));
        while (stack.Count > 0)
        {
            object cur;
            try
            {
                if (!stack.Peek().MoveNext()) { stack.Pop(); continue; }
                cur = stack.Peek().Current;
            }
            catch (System.Exception e)
            {
                Debug.LogException(e);
                SetStatus("error (see console)");
                SessionLog($"ERROR {e.GetType().Name}: {e.Message}");
                break;
            }
            if (cur is IEnumerator nested) { stack.Push(nested); continue; }
            yield return cur;
        }
        m_Busy = false;
    }

    IEnumerator HandleTurn(string user)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Intents the model was never trained on (stop_vacuum, volume_up/down, introduce_self) are matched
        // first; their call goes through the same parser + schema gate + executor as a generated one.
        // Arabic / Turkish → the English command the model was trained on ("أطفئ أضواء المطبخ", "mutfak ışığını kapat" → "turn off the kitchen light").
        string modelText = NativeCommands.ForModel(user);
        if (modelText != user) SessionLog($"{NativeCommands.Tag(user)}→EN {modelText}");
        string raw = null;
        // Arabic or Turkish the rewrite can't read is conversation: the model never saw either and would invent calls for it.
        bool arabicChat = modelText == user && NativeCommands.IsNative(user);
        // An Arabic or Turkish question the rules recognised as a search: the call is built here with the topic in its original
        // spelling, since FunctionGemma garbles Arabic it has to copy ("لبنان" → "linger", "عاصمة فرنسا" → "اصمه فرنسا").
        bool arabicSearch = modelText != user && modelText.StartsWith(NativeCommands.SearchPrefix, System.StringComparison.Ordinal);
        var local = arabicChat || arabicSearch ? null : LocalIntents.Match(modelText);
        if (arabicChat) SessionLog($"{NativeCommands.Tag(user)}    no command, chat");
        else if (arabicSearch)
        {
            var topic = NativeCommands.SearchTopic(user);
            raw = $"call:web_search{{query:<escape>{topic}<escape>}}";
            SessionLog($"{NativeCommands.Tag(user)}    search {topic}");
        }
        else if (local != null) { raw = $"call:{local}{{}}"; SessionLog($"LOCAL {local}"); }
        else yield return _agent.GenerateCallRoutine(modelText, r => raw = r);
        long agentMs = sw.ElapsedMilliseconds;

        var calls = new List<ParsedCall>();
        var rejected = new List<string>();
        foreach (var pc in FgCallParser.ParseAll(raw ?? ""))
        {
            var res = m_Validator.Validate(pc);
            if (res.Ok) calls.Add(pc); else rejected.Add(res.Reason);
        }

        if (modelText != user) PinRewrittenCity(calls, modelText);
        m_SearchText = calls.Count == 1 && calls[0].Name == "web_search" ? user : null;

        // Reflect the tool call in the status UI IMMEDIATELY after generation — before
        // Tiger walks over and the device acts — so the feedback isn't delayed by the walk.
        string callLabel = calls.Count > 0 ? string.Join(" | ", calls.ConvertAll(FormatCall)) : "";
        if (calls.Count > 0)
            SetStatus($"{callLabel} {agentMs}ms");

        m_NetSegs.Clear();
        var responses = new List<string>();
        foreach (var call in calls)
        {
            yield return ExecuteCall(call, responses);
        }

        // Info/web tools hit the network: the on-device generation time followed by each
        // network op's own labelled timing (built in ExecuteCall), e.g.
        // "web_search{q} 1600ms + fetch 240ms + cloud_llm 900ms".
        if (calls.Count > 0 && m_NetSegs.Count > 0)
            SetStatus($"{callLabel} {agentMs}ms + {string.Join(" + ", m_NetSegs)}");

        bool usedCloud = false; long cloudMs = 0;
        if (calls.Count == 0)
        {
            if (_useCloudFallback)
            {
                string ans = null;
                yield return Wait(m_Llm.CompleteAsync(CloudSystemPrompt, user), a => ans = AnswerWriter.Clean(a, AppLanguage.Current));
                cloudMs = (long)m_Llm.LastMs;
                if (ans != null) { usedCloud = true; responses.Add(ans); }
                else
                {
                    SessionLog($"LLM   no reply ({m_Llm.LastError ?? "not in the selected language"})");
                    responses.Add(AgentReplies.CantHandle);
                }
            }
            else responses.Add(AgentReplies.CantHandle);
        }

        sw.Stop();
        var answer = string.Join(" ", responses);
        ShowResponse(answer);
        Speak(answer);
        SessionLog($"RAW   {(raw ?? "").Replace('\n', ' ')}");
        if (calls.Count > 0) SessionLog($"CALLS {string.Join(" | ", calls.ConvertAll(c => c.Raw))}");
        SessionLog(usedCloud ? $"CLOUD {answer} (route={cloudMs}ms)" : $"AGENT {answer}");
        if (rejected.Count > 0) SessionLog($"GATE-REJECT {string.Join("; ", rejected)}");
        SessionLog($"TIME  agent={agentMs}ms total={sw.ElapsedMilliseconds}ms" + (usedCloud ? $" cloud={cloudMs}ms" : ""));
        HarvestLog(user, calls, raw, usedCloud, rejected.Count > 0);
        // tool-call status was already shown right after generation; only cloud / no-tool
        // outcomes are known this late, so update the status just for those.
        if (usedCloud) SetStatus($"cloud llm {cloudMs}ms");
        else if (calls.Count == 0) SetStatus($"no tool {agentMs}ms");
    }

    // An Arabic or Turkish turn's rewrite names the city in English ("what's the weather in Dubai"). FunctionGemma can't copy a
    // city it never saw in training ("Dubai" → "dubli", in English too), so for those turns the rewrite's city wins
    // whenever the model's city isn't in the sentence. English and Korean turns keep the model's argument.
    static void PinRewrittenCity(List<ParsedCall> calls, string modelText)
    {
        var at = modelText.IndexOf(" in ", System.StringComparison.Ordinal);
        if (at < 0) return;
        var city = modelText[(at + 4)..].Replace(" the day after tomorrow", "").Replace(" tomorrow", "").Trim();
        if (city.Length == 0) return;
        foreach (var call in calls)
        {
            if (call.Name != "get_weather" && call.Name != "get_time") continue;
            for (int i = 0; i < call.Args.Count; i++)
                if (call.Args[i].Key == "city" && modelText.IndexOf(call.Args[i].Value ?? "", System.StringComparison.OrdinalIgnoreCase) < 0)
                {
                    SessionLog($"CITY  {call.Args[i].Value} → {city} (from the rewrite)");
                    call.Args[i] = new KeyValuePair<string, string>("city", city);
                }
        }
    }

    // Compact "name{val1,val2}" for the status line, e.g. turn_on_tv{거실}, set_volume{거실,30}.
    static string FormatCall(ParsedCall c)
    {
        var vals = new List<string>();
        foreach (var kv in c.Args) vals.Add(kv.Value);
        return $"{c.Name}{{{string.Join(",", vals)}}}";
    }

    IEnumerator ExecuteCall(ParsedCall call, List<string> responses)
    {
        string roomStr = Arg(call, "room");
        HomeDeviceController.Room room = default;
        bool haveRoom = _home != null && roomStr != null && _home.TryResolveRoom(roomStr, out room);
        string rn = haveRoom ? AgentReplies.Room(room) : roomStr;

        switch (call.Name)
        {
            case "turn_on_light":
            {
                if (!haveRoom) { responses.Add(NoRoom(roomStr)); break; }
                var b = Arg(call, "brightness");
                int? bi = b != null && int.TryParse(b, out var bv) ? bv : (int?)null;
                yield return _home.WalkTo(room);
                _home.SetLight(room, true, bi);
                responses.Add(AgentReplies.LightOn(rn, bi));
                break;
            }
            case "turn_off_light":
                if (!haveRoom) { responses.Add(NoRoom(roomStr)); break; }
                yield return _home.WalkTo(room); _home.SetLight(room, false);
                responses.Add(AgentReplies.LightOff(rn));
                break;
            case "set_light_color":
            {
                if (!haveRoom) { responses.Add(NoRoom(roomStr)); break; }
                var col = Arg(call, "color");
                yield return _home.WalkTo(room); _home.SetLightColor(room, col);
                responses.Add(AgentReplies.LightColor(rn, col));
                break;
            }
            // TV is a single device (lives in the Living Room) — no room arg.
            case "turn_on_tv":
            case "turn_off_tv":
            {
                bool on = call.Name == "turn_on_tv";
                var tvRoom = HomeDeviceController.Room.LivingRoom;
                yield return _home.WalkTo(tvRoom, HomeDeviceController.Device.Tv);
                _home.SetTv(tvRoom, on);
                responses.Add(AgentReplies.Tv(on));
                break;
            }
            // Computer is a single device (lives in the Bedroom) — no room arg.
            case "turn_on_computer":
            case "turn_off_computer":
            {
                bool on = call.Name == "turn_on_computer";
                var pcRoom = HomeDeviceController.Room.Bedroom;
                yield return _home.WalkTo(pcRoom, HomeDeviceController.Device.Computer);
                _home.SetComputer(pcRoom, on);
                responses.Add(AgentReplies.Computer(on));
                break;
            }
            // music/volume have no room — they target the single speaker (Living Room).
            case "play_music":
            {
                var sroom = HomeDeviceController.Room.LivingRoom;
                // genre in {rock,jazz,lofi}; no genre given => default jazz.
                var genre = Arg(call, "genre");
                if (string.IsNullOrEmpty(genre)) genre = "jazz";
                yield return _home.WalkTo(sroom, HomeDeviceController.Device.Speaker);
                if (_home.SetMusic(sroom, true, genre))
                    responses.Add(AgentReplies.Playing(genre));
                else responses.Add(AgentReplies.NoSpeaker);
                break;
            }
            case "stop_music":
            {
                var sroom = HomeDeviceController.Room.LivingRoom;
                yield return _home.WalkTo(sroom, HomeDeviceController.Device.Speaker);
                responses.Add(_home.SetMusic(sroom, false) ? AgentReplies.MusicStopped : AgentReplies.NoSpeaker);
                break;
            }
            case "set_volume":
            {
                var sroom = HomeDeviceController.Room.LivingRoom;
                var v = Arg(call, "volume"); int vi = int.TryParse(v, out var vv) ? vv : 50;
                yield return _home.WalkTo(sroom, HomeDeviceController.Device.Speaker);
                responses.Add(_home.SetVolume(sroom, vi) ? AgentReplies.VolumeSet(vi) : AgentReplies.NoSpeaker);
                break;
            }
            case "get_volume":
            {
                int cur = _home.GetVolume(HomeDeviceController.Room.LivingRoom);
                responses.Add(cur >= 0 ? AgentReplies.VolumeIs(cur) : AgentReplies.NoSpeaker);
                break;
            }
            // Vacuum is a single device (lives in the Bedroom) — no room arg. Walk up to
            // the robot first, then start it (same as walking to the computer).
            case "start_vacuum":
            {
                var vacRoom = HomeDeviceController.Room.Bedroom;
                yield return _home.WalkTo(vacRoom, HomeDeviceController.Device.Vacuum);
                _home.StartVacuum();
                responses.Add(AgentReplies.VacuumStarted);
                break;
            }
            // ---- local intents (merged from the voice agent; see LocalIntents) ----
            case "stop_vacuum":
            {
                var vacRoom = HomeDeviceController.Room.Bedroom;
                yield return _home.WalkTo(vacRoom, HomeDeviceController.Device.Vacuum);
                responses.Add(_home.StopVacuum() ? AgentReplies.VacuumStopped : AgentReplies.NoVacuum);
                break;
            }
            case "volume_up":
            case "volume_down":
            {
                var sroom = HomeDeviceController.Room.LivingRoom;
                int step = call.Name == "volume_up" ? SmartHomeTools.VolumeStep : -SmartHomeTools.VolumeStep;
                int target = Mathf.Clamp(_home.GetVolume(sroom) + step, 0, 100);
                yield return _home.WalkTo(sroom, HomeDeviceController.Device.Speaker);
                responses.Add(_home.SetVolume(sroom, target)
                    ? AgentReplies.VolumeStep(step > 0, target)
                    : AgentReplies.NoSpeaker);
                break;
            }
            case "introduce_self":
                responses.Add(AgentReplies.Introduction);
                break;
            case "get_weather":
            {
                var fsw = System.Diagnostics.Stopwatch.StartNew(); string wx = null;
                yield return AgentInfoApis.GetWeather(Arg(call, "city") ?? "", a => wx = a);
                fsw.Stop(); m_NetSegs.Add($"fetch {fsw.ElapsedMilliseconds}ms");
                responses.Add(wx); break;
            }
            case "get_time":
            {
                var fsw = System.Diagnostics.Stopwatch.StartNew(); string tm = null;
                yield return AgentInfoApis.GetTime(Arg(call, "city"), a => tm = a);
                fsw.Stop(); m_NetSegs.Add($"fetch {fsw.ElapsedMilliseconds}ms");
                responses.Add(tm); break;
            }
            case "get_location":
            {
                var fsw = System.Diagnostics.Stopwatch.StartNew(); string loc = null;
                yield return AgentInfoApis.GetLocation(a => loc = a);
                fsw.Stop(); m_NetSegs.Add($"fetch {fsw.ElapsedMilliseconds}ms");
                responses.Add(loc); break;
            }
            // web_search: the same pipeline as the VoiceAgentDemo scene. InfoAgent searches Wikidata / Wikipedia (and
            // DuckDuckGo + Bing in English), ranks the passages, and the language model writes the answer from the best
            // ones; without the model the best sentence is the answer.
            case "web_search":
            {
                string query = Arg(call, "query") ?? "";
                var question = m_SearchText ?? query;
                SetStatus($"web_search{{{query}}} searching...");
                InfoAnswer info = null;
                yield return Wait(m_Info.AnswerAsync(VoiceAgent.CommandCatalog.WebSearch, question, AppLanguage.Current,
                                                     step => SetStatus($"web_search{{{query}}} {step}")), a => info = a);
                foreach (var step in info.Steps) SessionLog($"INFO  {step}");
                m_NetSegs.Add($"search {info.Ms - info.WriteMs:F0}ms");
                if (info.WrittenBy != null) m_NetSegs.Add($"{info.WrittenBy} {info.WriteMs:F0}ms");
                responses.Add(info.Found && !string.IsNullOrEmpty(info.Speech) ? info.Speech : AgentReplies.NotFound(query));
                break;
            }
            default:
                responses.Add(AgentReplies.CantHandleCall(call.Name));
                break;
        }
    }

    static string NoRoom(string r) => AgentReplies.NoRoom(r);

    // The shared answer pipeline is async (Awaitable); the turn is a coroutine.
    static IEnumerator Wait<T>(Awaitable<T> task, System.Action<T> done)
    {
        var awaiter = task.GetAwaiter();
        while (!awaiter.IsCompleted) yield return null;
        done(awaiter.GetResult());
    }

    // The reply is spoken while it shows in the bubble; a new reply or the mic cuts it off.
    void Speak(string text)
    {
        if (!_speakReplies || _speech == null || !_speech.IsLoaded || string.IsNullOrWhiteSpace(text)) return;
        _ = _speech.Speak(text);
    }

    static string Arg(ParsedCall c, string key)
    {
        foreach (var kv in c.Args) if (kv.Key == key) return kv.Value;
        return null;
    }

    void SetStatus(string s) { if (_status != null) _status.text = s; }

    // ---- response shows in the world-space bubble above Tiger's head ----
    void ShowResponse(string text, float seconds = 6f)
    {
        if (_bubble == null || string.IsNullOrEmpty(text)) return;
        // Long answers stay up about as long as they take to say (~12 characters a second).
        _bubble.Say(text, Mathf.Max(seconds, 2f + text.Length / 12f));
    }

    // ---- UI polish: rounded corners on the button/input/status + English placeholder ----
    void StyleUI()
    {
        var round = RoundedSprite();
        RoundImage(_sendButton != null ? _sendButton.GetComponent<Image>() : null, round);
        RoundImage(_input != null ? _input.GetComponent<Image>() : null, round);
        if (_status != null) RoundImage(_status.GetComponentInParent<Image>(), round);
        ApplyLanguageLabels();
    }

    void ApplyLanguageLabels()
    {
        if (_input != null && _input.placeholder is TMP_Text ph)
            ph.text = AgentReplies.InputPlaceholder;
        if (_sendButton != null)
        {
            var label = _sendButton.GetComponentInChildren<TMP_Text>();
            if (label != null)
            {
                // "보내기" / "إرسال" are wider than "Send": shrink to fit the button on one line instead of wrapping.
                if (!label.enableAutoSizing)
                {
                    label.fontSizeMax = label.fontSize;
                    label.fontSizeMin = 16;
                    label.enableAutoSizing = true;
                    label.textWrappingMode = TextWrappingModes.NoWrap;
                }
                label.text = AgentReplies.Send;
            }
        }
    }

    void OnLanguageChanged(Lang lang)
    {
        ApplyLanguageLabels();
        // Text typed in the previous language would be sent in the wrong one.
        if (_input != null) _input.text = string.Empty;
    }

    void OnDestroy() => AppLanguage.Changed -= OnLanguageChanged;

    static void RoundImage(Image img, Sprite s)
    {
        if (img == null) return;
        img.sprite = s;
        img.type = Image.Type.Sliced;
    }

    static Sprite RoundedSprite() => UiRuntimeAssets.RoundedSprite(16f);

    static void SessionLog(string line)
    {
        try { File.AppendAllText(SessionLogPath, $"{System.DateTime.Now:HH:mm:ss}  {line}\n"); } catch { }
    }

    // ---- harvest log: one JSON object per turn, harvestable into training data ----
    static string JEsc(string s)
    {
        if (s == null) return "";
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            if (c == '\\' || c == '"') sb.Append('\\').Append(c);
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    void HarvestLog(string user, List<ParsedCall> calls, string raw, bool cloud, bool rejected)
    {
        var sb = new StringBuilder();
        sb.Append("{\"ts\":\"").Append(System.DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss")).Append("\",");
        sb.Append("\"user\":\"").Append(JEsc(user)).Append("\",");
        sb.Append("\"cloud\":").Append(cloud ? "true" : "false").Append(',');
        sb.Append("\"rejected\":").Append(rejected ? "true" : "false").Append(',');
        sb.Append("\"calls\":[");
        for (int i = 0; i < (calls?.Count ?? 0); i++)
        {
            var c = calls[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"name\":\"").Append(JEsc(c.Name)).Append("\",\"args\":{");
            bool f = true;
            foreach (var kv in c.Args)
            {
                if (!f) sb.Append(',');
                f = false;
                sb.Append('"').Append(JEsc(kv.Key)).Append("\":\"").Append(JEsc(kv.Value)).Append('"');
            }
            sb.Append("}}");
        }
        sb.Append("],\"raw\":\"").Append(JEsc(raw ?? "")).Append("\"}");
        try { File.AppendAllText(HarvestLogPath, sb.ToString() + "\n"); } catch { }
    }
}
