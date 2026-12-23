import { useEffect, useState, type FormEvent } from 'react'
import {
  ArrowLeft,
  Check,
  CircleAlert,
  Cloud,
  Database,
  HardDrive,
  LoaderCircle,
  RefreshCw,
  Settings,
} from 'lucide-react'
import { apiProviderPresets, getApiModels, localModelPresets } from '../../config/providers'
import type { BuildInfo, ProviderMode, ProviderSettings, ProviderTestResult } from '../../types'
import { api } from '../../services/api'

const frontendVersion = '2026.12.22.8'

type SettingsPageProps = {
  settings: ProviderSettings
  apiKey: string
  azureOcrKey: string
  isLoading: boolean
  isTestingProvider: boolean
  providerTest: ProviderTestResult | null
  setSettings: (settings: ProviderSettings) => void
  setApiKey: (value: string) => void
  setAzureOcrKey: (value: string) => void
  onSave: (event: FormEvent) => void
  onTest: (mode: ProviderMode) => void
  onTestOcr: () => void
  onBack: () => void
}

export function SettingsPage({
  settings,
  apiKey,
  azureOcrKey,
  isLoading,
  isTestingProvider,
  providerTest,
  setSettings,
  setApiKey,
  setAzureOcrKey,
  onSave,
  onTest,
  onTestOcr,
  onBack,
}: SettingsPageProps) {
  const [buildInfo, setBuildInfo] = useState<BuildInfo | null>(null)
  useEffect(() => { void api.buildInfo().then(setBuildInfo).catch(() => setBuildInfo(null)) }, [])
  const activeApiPreset = apiProviderPresets.find((preset) => preset.baseUrl === settings.apiBaseUrl)
  const apiModels = getApiModels(settings.apiBaseUrl)
  const looksLikeAnthropicKey =
    apiKey.trim().toLowerCase().startsWith('sk-ant-') || settings.apiKeyType === 'anthropic'
  const anthropicPreset = apiProviderPresets.find((preset) => preset.id === 'anthropic')!

  return (
    <div className="min-h-0 flex-1 overflow-y-auto p-5 sm:p-8">
      <form onSubmit={onSave} className="mx-auto max-w-3xl">
        <button type="button" className="mb-5 flex items-center gap-2 text-xs font-semibold text-[#8a6a3b] hover:text-[#5f401c]" onClick={onBack}><ArrowLeft size={14} />Back to workspace</button>
        <div className="rounded-2xl border border-[#e5d7c0] bg-[#fffefa] p-5 shadow-sm sm:p-7">
          <div className="mb-6 flex items-start gap-4">
            <div className="grid h-12 w-12 place-items-center rounded-2xl bg-[#f1ddb8] text-[#a86d1d]"><Settings size={21} /></div>
            <div><h2 className="text-xl font-bold">Processing configuration</h2><p className="mt-1 text-xs leading-5 text-[#8f7d64]">Administrator-only connection, credential, and model settings. Credentials are encrypted before storage.</p></div>
          </div>
          <section className="mb-7 rounded-xl border border-[#dce6d4] bg-[#f7fbf3] px-4 py-3 text-xs text-[#526544]">
            <div className="font-bold text-[#38532d]">Live deployment verification</div>
            <div className="mt-1 grid gap-1 sm:grid-cols-3"><span>Frontend: <strong>{frontendVersion}</strong></span><span>Backend: <strong>{buildInfo?.backendVersion ?? 'unavailable'}</strong></span><span>Release: <strong>{buildInfo ? `${buildInfo.releaseName} (${buildInfo.environment})` : 'could not verify'}</strong></span></div>
            {buildInfo && buildInfo.backendVersion !== frontendVersion && <p className="mt-2 font-semibold text-[#9a4d42]">The frontend and backend versions do not match. Deploy both builds before testing.</p>}
          </section>
          <section className="mb-7 border-b border-[#eee3d1] pb-6">
            <div><h3 className="text-base font-bold">Case Processing extraction</h3><p className="mt-1 text-xs leading-5 text-[#8f7d64]">Choose which service extracts the fixed headings from uploaded PDFs. Azure mode uses Azure Document Intelligence only; it does not call the hosted or local AI model.</p></div>
            <div className="mt-4 grid grid-cols-1 gap-3 sm:grid-cols-3">
              {([
                ['api', 'Hosted AI', 'Uses the configured hosted model'],
                ['local', 'Local AI', 'Uses the configured Ollama model'],
                ['azure', 'Azure Document Intelligence', 'OCR and field extraction in Azure'],
              ] as const).map(([mode, title, detail]) => <button type="button" key={mode} className={`provider-card ${settings.screeningProviderMode === mode ? 'provider-card-active' : ''}`} onClick={() => setSettings({ ...settings, screeningProviderMode: mode, ...(mode === 'azure' ? {} : { providerMode: mode }) })}>
                {mode === 'local' ? <HardDrive size={20} /> : <Cloud size={20} />}
                <div className="text-left"><div className="text-sm font-bold">{title}</div><div className="mt-1 text-[10px] text-[#917e62]">{detail}</div></div>
              </button>)}
            </div>
            {settings.screeningProviderMode === 'azure' && <div className="mt-5 space-y-4 rounded-xl border border-[#dbe5ef] bg-[#f5f9fc] p-4">
              <div><label className="field-label">Azure Document Intelligence endpoint</label><input aria-label="Azure Document Intelligence endpoint for Case Processing" className="field-input" value={settings.azureDocumentIntelligenceEndpoint} onChange={(event) => setSettings({ ...settings, azureDocumentIntelligenceEndpoint: event.target.value })} placeholder="https://your-resource.cognitiveservices.azure.com" /><p className="field-help">Use the resource endpoint only; do not include an API route.</p></div>
              <div className="grid gap-4 sm:grid-cols-2"><div><label className="field-label">Azure API key {settings.hasAzureDocumentIntelligenceKey && <span className="text-[#4f9268]">· configured</span>}</label><input aria-label="Azure API key for Case Processing" type="password" className="field-input" value={azureOcrKey} placeholder={settings.hasAzureDocumentIntelligenceKey ? 'Leave blank to keep current key' : 'Paste Azure key'} onChange={(event) => setAzureOcrKey(event.target.value)} /></div><div><label className="field-label">Field extraction model</label><input aria-label="Azure field extraction model" className="field-input" value={settings.azureDocumentIntelligenceModel} onChange={(event) => setSettings({ ...settings, azureDocumentIntelligenceModel: event.target.value })} placeholder="prebuilt-layout" /><p className="field-help">Usually prebuilt-layout for query fields.</p></div></div>
              <div className="rounded-xl border border-[#ead8bb] bg-[#fff8eb] p-3 text-[10px] leading-5 text-[#806541]">No custom classifier is needed. Azure Layout reads each PDF and the app groups pages using BOL number and page-number markers. Review the results when a PDF has no clear BOL boundaries or has multiple BOLs on the same page.</div>
              <button type="button" className="secondary-button" disabled={isTestingProvider || isLoading} onClick={onTestOcr}>{isTestingProvider ? <LoaderCircle size={14} className="animate-spin" /> : <RefreshCw size={14} />}Test Azure connection</button>
            </div>}
          </section>
          {settings.screeningProviderMode === 'api' ? (
            <div className="space-y-5">
              <div>
                <div className="mb-2 flex items-end justify-between">
                  <label className="field-label mb-0">Hosted processing endpoint</label>
                  <span className="text-[9px] text-[#9a866a]">Administrator configuration</span>
                </div>
                <div className="grid gap-2 sm:grid-cols-2">
                  {apiProviderPresets.map((preset) => (
                    <button
                      type="button"
                      key={preset.id}
                      className={`preset-card ${activeApiPreset?.id === preset.id ? 'preset-card-active' : ''}`}
                      onClick={() => setSettings({ ...settings, apiBaseUrl: preset.baseUrl, apiModel: preset.models[0] })}
                    >
                      <Cloud size={16} />
                      <span className="font-bold">{preset.label}</span>
                      <small>{preset.description}</small>
                    </button>
                  ))}
                </div>
              </div>
              <div>
                <label className="field-label">API base URL</label>
                <input aria-label="API base URL" className="field-input" value={settings.apiBaseUrl} onChange={(event) => setSettings({ ...settings, apiBaseUrl: event.target.value })} placeholder="https://provider.example/v1" />
                <p className="field-help">Use a preset above, or enter another compatible endpoint.</p>
              </div>
              <div className="grid gap-5 sm:grid-cols-2">
                <div>
                  <label className="field-label">Recommended model</label>
                  <select
                    aria-label="Recommended API model"
                    className="field-input"
                    value={apiModels.includes(settings.apiModel) ? settings.apiModel : ''}
                    onChange={(event) => event.target.value && setSettings({ ...settings, apiModel: event.target.value })}
                  >
                    <option value="">Choose a recommendation</option>
                    {apiModels.map((model) => <option key={model} value={model}>{model}</option>)}
                  </select>
                </div>
                <div>
                  <label className="field-label">API key {settings.hasApiKey && <span className="text-[#4f9268]">· configured</span>}</label>
                  <input aria-label="API key" type="password" className="field-input" value={apiKey} placeholder={settings.hasApiKey ? 'Leave blank to keep current key' : 'Paste provider API key'} onChange={(event) => setApiKey(event.target.value)} />
                </div>
              </div>
              <div>
                <label className="field-label">Model name</label>
                <input aria-label="API model name" className="field-input" value={settings.apiModel} onChange={(event) => setSettings({ ...settings, apiModel: event.target.value })} placeholder="Provider model identifier" />
                <p className="field-help">Select a recommendation or enter another model supported by your provider.</p>
              </div>
              <div className="rounded-xl border border-[#ead8bb] bg-[#fff8eb] p-3 text-[10px] leading-5 text-[#806541]">
                {activeApiPreset?.id === 'anthropic' ? (
                  <>Use a key from the <strong>Anthropic Console</strong>. The app will call Anthropic's native Messages API.</>
                ) : activeApiPreset?.id === 'openrouter' ? (
                  <>OpenRouter requires an <strong>OpenRouter API key</strong>. A key copied from the Anthropic Console will not work here.</>
                ) : (
                  <>New here? Choose <strong>OpenAI</strong> and <strong>gpt-4.1-mini</strong> for a straightforward starting setup.</>
                )}
              </div>
              {looksLikeAnthropicKey && activeApiPreset?.id !== 'anthropic' && (
                <div className="flex items-center gap-3 rounded-xl border border-[#e6b9a7] bg-[#fff3ed] p-3 text-[10px] text-[#88442f]">
                  <CircleAlert size={15} className="shrink-0" />
                  <span className="flex-1">This looks like a Claude Console key, but {activeApiPreset?.label ?? 'a custom provider'} is selected.</span>
                  <button type="button" className="secondary-button shrink-0" onClick={() => setSettings({ ...settings, apiBaseUrl: anthropicPreset.baseUrl, apiModel: anthropicPreset.models[0] })}>Use Anthropic</button>
                </div>
              )}
            </div>
          ) : settings.screeningProviderMode === 'local' ? (
            <div className="space-y-5">
              <div className="rounded-xl border border-[#ead8bb] bg-[#fff8eb] p-3 text-[10px] leading-5 text-[#806541]">
                Local mode requires Ollama running on this computer. Pick a smaller model when RAM or GPU memory is limited.
              </div>
              <div>
                <label className="field-label">Ollama base URL</label>
                <input aria-label="Ollama base URL" className="field-input" value={settings.localBaseUrl} onChange={(event) => setSettings({ ...settings, localBaseUrl: event.target.value })} />
              </div>
              <div>
                <label className="field-label">Choose a local model</label>
                <div className="grid gap-2 sm:grid-cols-2">
                  {localModelPresets.map((model) => (
                    <button type="button" key={model.value} className={`local-model-card ${settings.localModel === model.value ? 'local-model-card-active' : ''}`} onClick={() => setSettings({ ...settings, localModel: model.value })}>
                      <HardDrive size={16} />
                      <span><strong>{model.label}</strong><small>{model.detail}</small></span>
                      {settings.localModel === model.value && <Check size={15} className="ml-auto" />}
                    </button>
                  ))}
                </div>
              </div>
              <div>
                <label className="field-label">Custom Ollama model</label>
                <input aria-label="Local model name" className="field-input" value={settings.localModel} onChange={(event) => setSettings({ ...settings, localModel: event.target.value })} placeholder="Example: qwen3:8b" />
                <p className="field-help">The model must already be installed in Ollama.</p>
              </div>
            </div>
          ) : null}
          <div className="mt-7 flex items-center justify-between border-t border-[#eee3d1] pt-5">
            <div className="flex items-center gap-2 text-[10px] text-[#928069]"><Database size={14} />Settings saved in SQL Server</div>
            <div className="flex items-center gap-2">
              {settings.screeningProviderMode !== 'azure' && <button type="button" className="secondary-button" disabled={isTestingProvider || isLoading} onClick={() => onTest(settings.screeningProviderMode === 'local' ? 'local' : 'api')}>
                {isTestingProvider ? <LoaderCircle size={14} className="animate-spin" /> : <RefreshCw size={14} />}
                Test connection
              </button>}
              <button type="submit" className="primary-button" disabled={isLoading || isTestingProvider}>{isLoading && <LoaderCircle size={14} className="animate-spin" />}Save settings</button>
            </div>
          </div>
          {providerTest && (
            <div className={`mt-4 rounded-xl border p-3 text-[10px] leading-5 ${providerTest.success ? 'border-[#b9d7c2] bg-[#f1faf3] text-[#366347]' : 'border-[#e3b9aa] bg-[#fff4ef] text-[#8a432e]'}`}>
              <div className="flex items-center gap-2 font-bold">
                {providerTest.success ? <Check size={14} /> : <CircleAlert size={14} />}
                {providerTest.success ? 'Connection successful' : 'Connection failed'} · {providerTest.provider}
              </div>
              <div className="mt-1 break-all"><strong>Endpoint:</strong> {providerTest.endpoint}</div>
              <div className="mt-1 whitespace-pre-wrap">{providerTest.message}</div>
            </div>
          )}
        </div>
      </form>
    </div>
  )
}
