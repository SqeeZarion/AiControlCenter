import { HttpClient } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import {
  AgentRuntimeCatalogDto,
  AgentRuntimeConnectionDto,
  AgentRuntimeKind,
} from './runtime.models';

@Injectable({ providedIn: 'root' })
export class RuntimeApiService {
  private readonly http = inject(HttpClient);
  private readonly url = '/api/integrations/v1/agent-runtimes';

  list() {
    return this.http.get<AgentRuntimeConnectionDto[]>(this.url);
  }
  catalog() {
    return this.http.get<AgentRuntimeCatalogDto[]>(`${this.url}/catalog`);
  }
  create(
    runtimeType: Exclude<AgentRuntimeKind, 'NativeOpenAI'>,
    displayName: string,
    endpoint: string,
    secret: string | null,
    configurationJson: string,
  ) {
    return this.http.post<AgentRuntimeConnectionDto>(this.url, {
      runtimeType,
      displayName,
      endpoint,
      secret,
      configurationJson,
    });
  }
  update(
    id: string,
    displayName: string,
    endpoint: string,
    secret: string | null,
    configurationJson: string,
    version: number,
  ) {
    return this.http.put<AgentRuntimeConnectionDto>(`${this.url}/${encodeURIComponent(id)}`, {
      displayName,
      endpoint,
      secret,
      configurationJson,
      version,
    });
  }
  validate(id: string) {
    return this.http.post<AgentRuntimeConnectionDto>(
      `${this.url}/${encodeURIComponent(id)}/validate`,
      {},
    );
  }
  revoke(id: string) {
    return this.http.delete<void>(`${this.url}/${encodeURIComponent(id)}`);
  }
}
