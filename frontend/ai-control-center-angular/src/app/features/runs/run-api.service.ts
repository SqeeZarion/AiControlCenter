import { HttpClient, HttpParams } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import {
  AgentRunDto,
  AgentRunListDto,
  AgentRunPreflightDto,
  ExternalExecutionDto,
  ExternalExecutionCancellationDto,
  RunFilters,
  TestRunOutcome,
} from './run.models';

@Injectable({ providedIn: 'root' })
export class RunApiService {
  private readonly http = inject(HttpClient);
  private readonly baseUrl = '/api/orchestrator/v1/runs';

  list(filters: RunFilters) {
    let params = new HttpParams().set('page', filters.page).set('pageSize', filters.pageSize);
    if (filters.status) params = params.set('status', filters.status);
    if (filters.agentId) params = params.set('agentId', filters.agentId);
    return this.http.get<AgentRunListDto>(this.baseUrl, { params });
  }

  get(id: string) {
    return this.http.get<AgentRunDto>(`${this.baseUrl}/${encodeURIComponent(id)}`);
  }

  getExternalExecutions(id: string) {
    return this.http.get<ExternalExecutionDto[]>(
      `${this.baseUrl}/${encodeURIComponent(id)}/external-executions`,
    );
  }

  create(agentId: string, input: string, expectedOutcome?: TestRunOutcome) {
    const request =
      expectedOutcome === undefined ? { agentId, input } : { agentId, input, expectedOutcome };
    return this.http.post<AgentRunDto>(this.baseUrl, request);
  }
  resume(id: string, operationId: string) {
    return this.http.post<AgentRunDto>(`${this.baseUrl}/${encodeURIComponent(id)}/resume`, {
      operationId,
    });
  }

  cancel(id: string, operationId: string) {
    return this.http.post<ExternalExecutionCancellationDto>(
      `${this.baseUrl}/${encodeURIComponent(id)}/cancel`,
      { operationId },
    );
  }

  preflight(id: string) {
    return this.http.post<AgentRunPreflightDto>(
      `${this.baseUrl}/${encodeURIComponent(id)}/preflight`,
      {},
    );
  }
}
