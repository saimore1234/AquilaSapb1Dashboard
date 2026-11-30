import { apiClient } from './client';

export interface BusinessPartnerExportQuery {
  search?: string;
  active?: boolean;
}

export interface BusinessPartnerExportFile {
  blob: Blob;
  count: number;
}

const EXPORT_TIMEOUT_MS = 5 * 60_000;

/**
 * Every record matching the filters, built by the server. There is deliberately no page or page size here: the file must not depend on
 * what the screen happens to be showing.
 */
export async function exportBusinessPartners(kind: 'customers' | 'suppliers', query: BusinessPartnerExportQuery): Promise<BusinessPartnerExportFile> {
  try {
    const response = await apiClient.get<Blob>(`/${kind}/export`, { params: query, responseType: 'blob', timeout: EXPORT_TIMEOUT_MS });
    const header = response.headers['x-record-count'];
    const count = Number(header);
    // anything else (an old server answering with a web page, a proxy's notice) must not be saved as if it were the export
    if (header === undefined || !Number.isInteger(count)) throw new Error('The server did not return an export file. Please try again.');
    return { blob: response.data, count };
  } catch (error) {
    throw new Error(await errorMessage(error));
  }
}

/** An error answer arrives as a Blob here, because a file was asked for. */
async function errorMessage(error: unknown): Promise<string> {
  const e = error as { message?: string; response?: { status?: number; data?: unknown } };
  if (e.response?.data instanceof Blob) {
    try {
      const body = JSON.parse(await e.response.data.text());
      const message = body.message ?? body.Message;
      if (message) return message;
    } catch {
      /* not JSON: use the general message below */
    }
  }
  if (e.response) return `The export failed (error ${e.response.status}). Please try again.`;
  return e.message || 'The export failed. Please try again.';
}
