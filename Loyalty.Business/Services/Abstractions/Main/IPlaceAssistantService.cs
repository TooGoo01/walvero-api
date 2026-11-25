using Loyalty.Business.Dtos.Chatbot;
using System.Threading;
using System.Threading.Tasks;

namespace Loyalty.Business.Services.Abstractions.Main
{
    /// <summary>
    /// Chatbot beyni: LLM (Azure OpenAI) tool-calling loop-u. Provider-agnostik interfeys —
    /// gələcəkdə Claude/başqa provider-a keçid tək implementasiya faylı ilə mümkündür.
    /// </summary>
    public interface IPlaceAssistantService
    {
        Task<AssistantReply> AskAsync(ChatbotAskRequest request, CancellationToken ct = default);

        /// <summary>
        /// Streaming variant: cavab mətni yazıldıqca <paramref name="emit"/> ilə parça-parça ötürülür
        /// (status / delta / reset hadisələri). Qaytarılan dəyər yekun cavabdır (kartlar, davam sualları, log id).
        /// </summary>
        Task<AssistantReply> AskStreamAsync(
            ChatbotAskRequest request, System.Func<AssistantStreamEvent, Task> emit, CancellationToken ct = default);

        /// <summary>Super admin: sualı real pipeline-dan keçirib hər mərhələnin trace-ini qaytarır.</summary>
        Task<ChatbotSimulationResult> SimulateAsync(ChatbotSimulateRequest request, CancellationToken ct = default);
    }
}
